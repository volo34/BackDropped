"""Registro dei modelli di segmentazione, dietro un'unica interfaccia.

Ogni modello espone:

    predict(image_rgb: float32 [H,W,3] in [0,1]) -> alpha: float32 [h,w] in [0,1]

dove (h, w) e' la risoluzione a cui ha lavorato il modello, NON quella nativa
della foto. Il riporto a risoluzione nativa e' compito di refine.py: qui non si
fa nessun upscale, altrimenti si perderebbe l'informazione su quanto grezzo sia
davvero l'alpha.

I pesi vengono scaricati da HuggingFace alla prima esecuzione (~1 GB per
variante Swin-L). Un modello che non si carica non blocca il bake-off: viene
registrato come non disponibile con il motivo, e si va avanti.

Due backend. `torch` e' quello di sempre, e l'unico con CUDA. `onnx` e' onnxruntime
su CPU in fp32, per le macchine senza CUDA: stesso alpha, circa la meta' del tempo
di PyTorch CPU (STATO.md §1, ONNX-DIRECTML.md). Gli `.onnx` non vengono da
HuggingFace: li produce `bakeoff/export_onnx.py` e li cerca `onnx_dir()`.
"""

from __future__ import annotations

import gc
import os
import re
import sys
import time
from dataclasses import dataclass
from pathlib import Path
from typing import Callable

import cv2
import numpy as np

from removebg import catalogo

# Normalizzazione ImageNet: la usano BiRefNet, RMBG-2.0 e derivati.
IMAGENET_MEAN = np.array([0.485, 0.456, 0.406], dtype=np.float32)
IMAGENET_STD = np.array([0.229, 0.224, 0.225], dtype=np.float32)


@dataclass
class ModelSpec:
    key: str
    repo: str
    res: int
    license: str
    note: str
    builder: str  # quale funzione di caricamento usare
    # I modelli che producono alpha morbidi ("matting") vanno confrontati a parte
    # da quelli che producono maschere quasi binarie: sbagliano in modi diversi.
    soft_alpha: bool = False
    # Il commit HuggingFace da usare: ogni caricamento lo passa come `revision=`.
    # None solo per i modelli senza repository (inspyrenet, che e' un pacchetto pip).
    revision: str | None = None


# I modelli del prodotto stanno nel catalogo (`catalogo.json`, vedi catalogo.py): SPECS si
# riempie da li' (`set_catalog`). Questi sono solo del banco di prova (`bakeoff/`): non sono
# nel catalogo, quindi l'app non li propone ne' li scarica, ma anche loro hanno la revisione
# fissata (gli hash di main al 2026-12-01) perche' si caricano con trust_remote_code.
BENCH_SPECS: dict[str, ModelSpec] = {
    "birefnet_general": ModelSpec(
        key="birefnet_general",
        repo="ZhengPeng7/BiRefNet",
        res=1024,
        license="MIT",
        note="baseline SOTA hard-mask, DIS-VD S=0.911",
        builder="transformers_seg",
        revision="e2bf8e4460fc8fa32bba5ea4d94b3233d367b0e4",
    ),
    "birefnet_hr": ModelSpec(
        key="birefnet_hr",
        repo="ZhengPeng7/BiRefNet_HR",
        res=2048,
        license="MIT",
        note="addestrato a 2048; il migliore sui capelli, a volte over-corregge",
        builder="transformers_seg",
        revision="a7a562f6fd16021180f2f4348f4de003a2d3d1e1",
    ),
    "birefnet_dynamic": ModelSpec(
        key="birefnet_dynamic",
        repo="ZhengPeng7/BiRefNet_dynamic",
        res=1536,
        license="MIT",
        note="accetta risoluzioni 256-2304: si puo' evitare parte del downscale",
        builder="transformers_seg",
        revision="280306042f57b7a33854319da62fd86aaa89ec4c",
    ),
    "rmbg2": ModelSpec(
        key="rmbg2",
        repo="briaai/RMBG-2.0",
        res=1024,
        license="CC BY-NC 4.0 (SOLO uso non commerciale)",
        note="BRIA dichiara 90% vs 85% di BiRefNet su scene complesse; repo gated su HF",
        builder="transformers_seg",
        revision="6a88d6a65119856a743be87ec1e6bee6f08e1f93",
    ),
    "inspyrenet": ModelSpec(
        key="inspyrenet",
        repo="transparent-background (pip)",
        res=1024,
        license="MIT",
        note="baseline di velocita', non SOTA — serve come pavimento di confronto",
        builder="inspyrenet",
    ),
    # ben2 e i candidati del 2026-12-03 sono nel catalogo dal numero 5 (2026-12-04).
}

# Il registro, riempito dal catalogo piu' i modelli del banco di prova. E' un dizionario
# unico, modificato sul posto da `set_catalog`: chi ha fatto `registry.SPECS` lo vede aggiornato.
# `res` e' la risoluzione a cui il modello e' stato addestrato: cambiarla degrada la
# qualita', quindi e' un default e non un parametro libero.
_loaded = False


class _Lazy(dict):
    """Un dizionario che al primo accesso carica il catalogo incluso, se nessuno ha ancora
    chiamato `set_catalog`. Niente lettura del file all'import: un catalogo incluso rotto non
    deve far cadere `import removebg.registry` (il motore chiama `set_catalog` da solo, con
    il file di `--catalogo` se c'e', e risponde con un `fatal` se non si legge)."""

    def _ensure(self) -> None:
        if not _loaded:
            set_catalog()


def _wrap(name: str):
    base = getattr(dict, name)

    def method(self, *a, **k):
        self._ensure()
        return base(self, *a, **k)

    return method


for _name in ("__getitem__", "__contains__", "__iter__", "__len__", "get", "keys", "values",
              "items", "copy", "__eq__", "__repr__"):
    setattr(_Lazy, _name, _wrap(_name))

SPECS: dict[str, ModelSpec] = _Lazy()
CATALOG: dict[str, catalogo.Entry] = _Lazy()


def set_catalog(path=None) -> None:
    """Costruisce SPECS dal catalogo (il file indicato, altrimenti `removebg/catalogo.json`).
    Solleva catalogo.CatalogError se il file non si puo' usare; le voci non valide si scartano."""
    global _loaded
    entries = catalogo.load_catalog(path)
    dict.clear(SPECS)
    dict.clear(CATALOG)
    dict.update(SPECS, BENCH_SPECS)
    for e in entries:
        dict.__setitem__(CATALOG, e.key, e)
        dict.__setitem__(SPECS, e.key, ModelSpec(
            key=e.key, repo=e.repo, res=e.res, license=e.license, note=e.description,
            builder=e.loader, soft_alpha=e.soft_alpha, revision=e.revision,
        ))
    _loaded = True

# Sottoinsieme di default: copre l'intero spazio delle scelte (hard vs soft alpha,
# 1024 vs 2048, MIT vs non-commerciale, pesante vs leggero) senza scaricare 6 GB.
DEFAULT_MODELS = [
    "birefnet_hr_matting",
    "birefnet_hr",
    "birefnet_matting",
    "ben2",
    "rmbg2",
    "birefnet_lite",
]


class ModelUnavailable(RuntimeError):
    """Il modello non si e' potuto caricare. Il bake-off prosegue senza."""


# ---------------------------------------------------------------- preprocess


def _fit_to_square(image: np.ndarray, res: int, mode: str) -> tuple[np.ndarray, dict]:
    """Porta l'immagine a res x res. Restituisce anche come annullare l'operazione.

    `stretch` e' quello che fa il codice ufficiale di BiRefNet: resize diretto a
    quadrato, deformando l'aspect ratio. E' anche la condizione in cui i pesi sono
    stati addestrati, quindi e' il default.

    `letterbox` preserva l'aspect ratio con bande nere. Piu' "corretto" in teoria,
    ma fa vedere al modello una distribuzione che non ha mai visto in training e
    gli spreca risoluzione utile. E' un parametro proprio perche' quale delle due
    vinca su foto vere e' una domanda empirica, non teorica.
    """
    h, w = image.shape[:2]
    if mode == "stretch":
        resized = cv2.resize(image, (res, res), interpolation=cv2.INTER_AREA)
        return resized, {"mode": "stretch", "orig": (h, w)}

    if mode == "letterbox":
        scale = res / max(h, w)
        nh, nw = max(int(round(h * scale)), 1), max(int(round(w * scale)), 1)
        resized = cv2.resize(image, (nw, nh), interpolation=cv2.INTER_AREA)
        canvas = np.zeros((res, res, 3), dtype=np.float32)
        top = (res - nh) // 2
        left = (res - nw) // 2
        canvas[top : top + nh, left : left + nw] = resized
        return canvas, {"mode": "letterbox", "orig": (h, w), "box": (top, left, nh, nw)}

    raise ValueError(f"fit mode sconosciuto: {mode!r}")


def _unfit_alpha(alpha: np.ndarray, meta: dict) -> np.ndarray:
    """Riporta l'alpha nel sistema di coordinate dell'immagine originale.

    Non riporta alla risoluzione nativa: solo all'aspect ratio corretto, cosi'
    refine.py riceve un alpha grezzo geometricamente coerente con la foto.
    """
    if meta["mode"] == "stretch":
        return alpha
    top, left, nh, nw = meta["box"]
    return alpha[top : top + nh, left : left + nw]


def _normalize(image_square: np.ndarray) -> np.ndarray:
    return (image_square - IMAGENET_MEAN) / IMAGENET_STD


# ---------------------------------------------------------------- loaders


def _load_transformers_seg(spec: ModelSpec, device: str, half: bool) -> Callable:
    """BiRefNet, RMBG-2.0 e ogni derivato esposto come AutoModelForImageSegmentation."""
    import torch
    from transformers import AutoModelForImageSegmentation

    try:
        model = AutoModelForImageSegmentation.from_pretrained(
            spec.repo, revision=spec.revision, trust_remote_code=True
        )
    except Exception as exc:  # rete assente, repo gated, codice remoto rotto
        raise ModelUnavailable(f"{spec.repo}: {type(exc).__name__}: {exc}") from exc

    model.eval().to(device)

    # La precisione NON la decidiamo solo noi: alcuni checkpoint (per esempio
    # ZhengPeng7/BiRefNet_HR-matting) sono pubblicati con i pesi in fp16, quindi
    # il modello si carica in half-precision anche se non lo abbiamo chiesto. Se
    # gli si passa un tensore float32 fallisce con "Input type (float) and bias
    # type (struct c10::Half) should be the same". Quindi: si impone la precisione
    # desiderata e poi si LEGGE quella effettiva dai parametri.
    if half and device == "cuda":
        # FP16 solo su CUDA con tensor core: su CPU e' emulato e piu' lento, su
        # Pascal (P620) il rate FP16 e' 1/64 quindi sarebbe controproducente.
        model.half()
    else:
        # Include il caso "checkpoint fp16 su CPU": va riportato a float32,
        # altrimenti molte op non hanno kernel CPU per half.
        model.float()

    try:
        dtype = next(model.parameters()).dtype
    except StopIteration:
        dtype = torch.float32

    def predict(image: np.ndarray, res: int, fit: str) -> np.ndarray:
        square, meta = _fit_to_square(image, res, fit)
        tensor = torch.from_numpy(_normalize(square)).permute(2, 0, 1)[None].to(device, dtype)
        with torch.no_grad():
            out = model(tensor)
        # BiRefNet restituisce una lista di mappe a scale diverse: l'ultima e'
        # quella finale alla risoluzione d'ingresso.
        logits = out[-1] if isinstance(out, (list, tuple)) else out
        if isinstance(logits, (list, tuple)):
            logits = logits[-1]
        alpha = torch.sigmoid(logits.float())[0, 0].cpu().numpy().astype(np.float32)
        return _unfit_alpha(alpha, meta)

    def unload() -> None:
        nonlocal model
        del model
        gc.collect()
        if device == "cuda":
            torch.cuda.empty_cache()

    predict.unload = unload  # type: ignore[attr-defined]
    # La precisione effettiva, non quella richiesta: serve al report per non
    # attribuire un tempo fp32 a una configurazione fp16 o viceversa.
    predict.actual_dtype = "fp16" if dtype == torch.float16 else "fp32"  # type: ignore[attr-defined]
    return predict


def _exec_hub_module(name: str, path: str, repo: str) -> object:
    """Esegue un modulo .py scaricato da HF (BEN2.py, ben3.py) senza scrivere __pycache__ nella
    snapshot della cache: sarebbe un file in piu' che `modelli` conta nella dimensione."""
    import importlib.util
    import sys

    module_spec = importlib.util.spec_from_file_location(name, path)
    if module_spec is None or module_spec.loader is None:
        raise ModelUnavailable(f"{repo}: {Path(path).name} non importabile")
    module = importlib.util.module_from_spec(module_spec)
    previous = sys.dont_write_bytecode
    sys.dont_write_bytecode = True
    try:
        module_spec.loader.exec_module(module)
    finally:
        sys.dont_write_bytecode = previous
    return module


def _load_ben2(spec: ModelSpec, device: str, half: bool) -> Callable:
    """BEN2: modulo Python e checkpoint distribuiti come file sciolti su HF."""
    import torch
    from huggingface_hub import hf_hub_download
    from PIL import Image

    try:
        module_path = hf_hub_download(repo_id=spec.repo, filename="BEN2.py", revision=spec.revision)
        ckpt_path = hf_hub_download(repo_id=spec.repo, filename="BEN2_Base.pth", revision=spec.revision)
    except Exception as exc:
        raise ModelUnavailable(f"{spec.repo}: download fallito: {exc}") from exc

    try:
        ben2 = _exec_hub_module("ben2_remote", module_path, spec.repo)
        model = ben2.BEN_Base().to(device).eval()
        model.loadcheckpoints(ckpt_path)
    except ModelUnavailable:
        raise
    except Exception as exc:
        raise ModelUnavailable(f"{spec.repo}: init fallito: {type(exc).__name__}: {exc}") from exc

    def predict(image: np.ndarray, res: int, fit: str) -> np.ndarray:
        # BEN2 vuole una PIL e gestisce il resize internamente (la pipeline CGM
        # lavora a piena risoluzione sui pixel a bassa confidenza), quindi qui
        # NON pre-ridimensioniamo: gli diamo la foto come e'.
        pil = Image.fromarray((image * 255.0 + 0.5).astype(np.uint8), mode="RGB")
        with torch.no_grad():
            rgba = model.inference(pil)
        arr = np.asarray(rgba.convert("RGBA"), dtype=np.float32) / 255.0
        return arr[..., 3]

    def unload() -> None:
        nonlocal model
        del model
        gc.collect()
        if device == "cuda":
            torch.cuda.empty_cache()

    predict.unload = unload  # type: ignore[attr-defined]
    return predict


def _load_nobg_birefnet(spec: ModelSpec, device: str, half: bool) -> Callable:
    """BiRefNet nel formato del pacchetto `nobg` (FeyNobg), dal codice in removebg/terzi/nobg."""
    import torch

    try:
        from removebg.terzi.nobg import BiRefNet as NobgBiRefNet

        model = NobgBiRefNet.from_pretrained(spec.repo, revision=spec.revision)
    except Exception as exc:
        raise ModelUnavailable(f"{spec.repo}: {type(exc).__name__}: {exc}") from exc

    model.eval().to(device)
    if half and device == "cuda":
        model.half()
    else:
        model.float()
    dtype = next(model.parameters()).dtype

    def predict(image: np.ndarray, res: int, fit: str) -> np.ndarray:
        square, meta = _fit_to_square(image, res, fit)
        tensor = torch.from_numpy(_normalize(square)).permute(2, 0, 1)[None].to(device, dtype)
        with torch.no_grad():
            logits = model(tensor)["logits"]
        alpha = torch.sigmoid(logits.float())[0, 0].cpu().numpy().astype(np.float32)
        return _unfit_alpha(alpha, meta)

    def unload() -> None:
        nonlocal model
        del model
        gc.collect()
        if device == "cuda":
            torch.cuda.empty_cache()

    predict.unload = unload  # type: ignore[attr-defined]
    predict.actual_dtype = "fp16" if dtype == torch.float16 else "fp32"  # type: ignore[attr-defined]
    return predict


def _load_ben3(spec: ModelSpec, device: str, half: bool) -> Callable:
    """BEN3: ben3.py e ben3.pth del repository alla revisione fissata (DINOv3 costruito dalla
    config, pesi tutti nel .pth, niente download da Meta)."""
    import torch
    import torch.nn.functional as F
    from huggingface_hub import hf_hub_download

    try:
        module_path = hf_hub_download(repo_id=spec.repo, filename="ben3.py", revision=spec.revision)
        ckpt_path = hf_hub_download(repo_id=spec.repo, filename="ben3.pth", revision=spec.revision)
        ben3 = _exec_hub_module("ben3_remote", module_path, spec.repo)
        # Il checkpoint chiama i blocchi di DINOv3 "encoder.layer.N", transformers 5.x li
        # annida in "encoder.model.layer.N": stessi pesi, nomi diversi. Si rimappano e si
        # carica con strict=True (nessuna chiave in piu' o in meno), poi si monta l'oggetto
        # BEN3 come fa il suo __init__.
        net = ben3.DPTSegmentation()
        target = set(net.state_dict())
        raw = torch.load(ckpt_path, map_location="cpu", weights_only=True)
        state = {}
        for k, v in raw.items():
            if k not in target and k.startswith("encoder."):
                alt = "encoder.model." + k[len("encoder."):]
                if alt in target:
                    k = alt
            state[k] = v
        net.load_state_dict(state, strict=True)
        use_fp16 = bool(half and device == "cuda")
        model = ben3.BEN3.__new__(ben3.BEN3)
        model.image_size = int(spec.res)
        model._requested_fp16 = use_fp16
        model.device = torch.device(device)
        model.use_fp16 = use_fp16
        model.fp = torch.float16 if use_fp16 else torch.float32
        model.amp_dtype = torch.float16
        model.model = net.to(device=model.device, dtype=model.fp).eval()
        model._imagenet_mean = torch.tensor([0.485, 0.456, 0.406], device=model.device).view(1, 3, 1, 1)
        model._imagenet_std = torch.tensor([0.229, 0.224, 0.225], device=model.device).view(1, 3, 1, 1)
        model._compiled = False
        model._compile_mode = "reduce-overhead"
    except ModelUnavailable:
        raise
    except Exception as exc:
        raise ModelUnavailable(f"{spec.repo}: {type(exc).__name__}: {exc}") from exc

    def predict(image: np.ndarray, res: int, fit: str) -> np.ndarray:
        h, w = image.shape[:2]
        rgb = (image * 255.0 + 0.5).clip(0, 255).astype(np.uint8)
        batch = model._rgb_arrays_to_tensor([rgb])  # resize a image_size, [0,1]
        mask = model.forward(batch)  # sigmoid, [1,H,W]
        mask = F.interpolate(mask[:, None].float(), size=(h, w), mode="bilinear", align_corners=False)
        return mask[0, 0].clamp(0.0, 1.0).cpu().numpy().astype(np.float32)

    def unload() -> None:
        nonlocal model
        del model
        gc.collect()
        if device == "cuda":
            torch.cuda.empty_cache()

    predict.unload = unload  # type: ignore[attr-defined]
    predict.actual_dtype = "fp16" if (half and device == "cuda") else "fp32"  # type: ignore[attr-defined]
    return predict


def _load_withoutbg(spec: ModelSpec, device: str, half: bool) -> Callable:
    """withoutBG Open Weights: pipeline ONNX a piu' reti, dal codice in removebg/terzi/withoutbg.
    Gira sempre su CPU (il motore ha onnxruntime solo CPU). Il pacchetto scarica i suoi file alla
    revisione che ha scritta dentro: deve essere quella del catalogo."""
    from PIL import Image

    try:
        from removebg.terzi.withoutbg import OpenWeightsModel
        from removebg.terzi.withoutbg import models as wbg_models

        if spec.revision != wbg_models.HF_REVISION or spec.repo != wbg_models.HF_REPO_ID:
            raise ModelUnavailable(
                f"withoutbg: il catalogo chiede {spec.repo}@{spec.revision}, il codice incluso "
                f"usa {wbg_models.HF_REPO_ID}@{wbg_models.HF_REVISION}")
        model = OpenWeightsModel()
        # Non model.preload(): aprirebbe tutte e quattro le reti, compreso stroke_edit (il
        # pennello, mai usato qui) e BiRefNet (~1 GB, solo per le foto che il router gli
        # manda), con lo SHA-256 di ognuna. Qui si legge e si valida il .onnx.json, poi si
        # aprono (con lo SHA-256) le due reti che ogni foto usa; di BiRefNet si controlla solo
        # che il file ci sia: si verifica e si apre alla prima foto che lo chiede.
        model._ensure_models_loaded()
        routed = model.routed
        if routed is None:
            raise ModelUnavailable("withoutbg: il .onnx.json non descrive la pipeline routed")
        for name in ("router", "coarse"):
            routed._session(name)
        routed.resolve_file(routed.sidecar["birefnet"]["file"])
    except ModelUnavailable:
        raise
    except Exception as exc:
        raise ModelUnavailable(f"withoutbg: {type(exc).__name__}: {exc}") from exc

    def predict(image: np.ndarray, res: int, fit: str) -> np.ndarray:
        pil = Image.fromarray((image * 255.0 + 0.5).clip(0, 255).astype(np.uint8), mode="RGB")
        try:
            alpha = model.estimate_alpha(pil)
        except ValueError as exc:
            # BiRefNet si verifica solo qui, alla prima foto che il router gli manda.
            if "checksum mismatch" not in str(exc):
                raise
            from removebg import testi
            from removebg.pipeline import UserError

            print(f"withoutbg: {exc}", file=sys.stderr)
            raise UserError(testi.text("model_files_damaged")) from exc
        return np.asarray(alpha.convert("L"), dtype=np.float32) / 255.0

    def unload() -> None:
        nonlocal model
        del model
        gc.collect()

    predict.unload = unload  # type: ignore[attr-defined]
    predict.actual_dtype = "fp32"  # type: ignore[attr-defined]
    return predict


# Il dispositivo su cui il caricatore gira comunque, qualunque si chieda: vedi `effective_device`.
_load_withoutbg.only_device = "cpu"  # type: ignore[attr-defined]


def _load_inspyrenet(spec: ModelSpec, device: str, half: bool) -> Callable:
    from PIL import Image

    try:
        from transparent_background import Remover

        remover = Remover(mode="base", jit=False, device=device)
    except Exception as exc:
        raise ModelUnavailable(f"transparent-background: {type(exc).__name__}: {exc}") from exc

    def predict(image: np.ndarray, res: int, fit: str) -> np.ndarray:
        pil = Image.fromarray((image * 255.0 + 0.5).astype(np.uint8), mode="RGB")
        out = remover.process(pil, type="map")
        arr = np.asarray(out.convert("L"), dtype=np.float32) / 255.0
        return arr

    def unload() -> None:
        nonlocal remover
        del remover
        gc.collect()

    predict.unload = unload  # type: ignore[attr-defined]
    return predict


# ---------------------------------------------------------------- ONNX

# Dove stanno gli export: la variabile d'ambiente vince, altrimenti la cartella
# dell'utente. Non `bakeoff/cache/onnx`: il prodotto non dipende dal banco di prova
# (`export_onnx.py install` copia li' gli export).
ONNX_DIR_ENV = "REMOVEBG_ONNX_DIR"


def onnx_dir() -> Path:
    env = os.environ.get(ONNX_DIR_ENV)
    if env:
        return Path(env)
    return Path(os.environ.get("LOCALAPPDATA") or Path.home()) / "removebg" / "onnx"


def onnx_model_path(key: str) -> Path:
    """Solo fp32: in fp16 l'alpha di `hr_matting` e' sbagliato (ONNX-DIRECTML.md).

    Limite noto: l'export non e' legato alla `revisione` del catalogo. Cambiando la revisione
    di un modello va rifatto `export_onnx.py` (che esporta la revisione fissata), altrimenti
    il backend onnx continua a usare il vecchio export."""
    if not re.fullmatch(r"[A-Za-z0-9_]+", key):
        raise ValueError(f"chiave non valida per un export onnx: {key!r}")
    directory = onnx_dir()
    return catalogo.inside(directory, directory / f"{key}_fp32.onnx")


def _load_onnx(spec: ModelSpec, device: str, half: bool) -> Callable:
    """Un export di `export_onnx.py`, su onnxruntime CPU in fp32."""
    if device != "cpu" or half:
        # DirectML e' stato scartato (ONNX-DIRECTML.md), CUDA passa da PyTorch.
        raise ValueError(f"il backend onnx e' solo CPU fp32, non {device} half={half}")
    path = onnx_model_path(spec.key)
    if not path.exists():
        raise ModelUnavailable(
            f"{path} non esiste: va esportato con bakeoff/export_onnx.py (export, poi install)"
        )
    try:
        import onnxruntime as ort
    except ImportError as exc:
        raise ModelUnavailable(f"onnxruntime non installato: {exc}") from exc

    opts = ort.SessionOptions()
    opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    # Senza arena: con i default `hr_matting` a 2048 supera i 29 GB di memoria privata,
    # senza scende a 15,9 GB alla stessa velocita' (52 s su PC A contro 138 s di
    # PyTorch CPU, che ne usa 12,4). Il pattern di memoria non cambia niente, e
    # ORT_ENABLE_BASIC e' piu' lento senza risparmiare RAM (ONNX-CPU.md).
    opts.enable_cpu_mem_arena = False
    opts.log_severity_level = 3
    session = ort.InferenceSession(str(path), opts, providers=["CPUExecutionProvider"])
    # Il provider attivo, non quello chiesto (STATO.md §4 trappola 4).
    active = session.get_providers()
    if active[0] != "CPUExecutionProvider":
        raise ModelUnavailable(f"onnxruntime ha attivato {active}, non la CPU")
    inp = session.get_inputs()[0]
    fixed_res = inp.shape[-1]

    from scipy.special import expit

    def predict(image: np.ndarray, res: int, fit: str) -> np.ndarray:
        # L'export ha l'ingresso fisso: un'altra risoluzione e' un altro export.
        if res != fixed_res:
            raise ValueError(f"{path.name} e' esportato a {fixed_res}, chiesto {res}")
        square, meta = _fit_to_square(image, res, fit)
        tensor = np.ascontiguousarray(_normalize(square).transpose(2, 0, 1)[None], dtype=np.float32)
        logits = session.run(None, {inp.name: tensor})[0]
        alpha = expit(logits[0, 0].astype(np.float32)).astype(np.float32)
        return _unfit_alpha(alpha, meta)

    def unload() -> None:
        nonlocal session
        del session
        gc.collect()

    predict.unload = unload  # type: ignore[attr-defined]
    predict.actual_dtype = "fp32"  # type: ignore[attr-defined]
    return predict


BUILDERS: dict[str, Callable[[ModelSpec, str, bool], Callable]] = {
    "transformers_seg": _load_transformers_seg,
    "ben2": _load_ben2,
    "inspyrenet": _load_inspyrenet,
    "nobg_birefnet": _load_nobg_birefnet,
    "ben3": _load_ben3,
    "withoutbg": _load_withoutbg,
}


# ---------------------------------------------------------------- API pubblica


class LoadedModel:
    """Un modello caricato, con misura del tempo di inferenza."""

    def __init__(self, spec: ModelSpec, predict: Callable, device: str, dtype: str,
                 backend: str = "torch"):
        self.spec = spec
        self._predict = predict
        self.device = device
        self.dtype = dtype
        self.backend = backend

    def predict(
        self, image: np.ndarray, res: int | None = None, fit: str = "stretch"
    ) -> tuple[np.ndarray, float]:
        res = res or self.spec.res
        t = time.perf_counter()
        alpha = self._predict(image, res, fit)
        return np.clip(alpha, 0.0, 1.0).astype(np.float32), time.perf_counter() - t

    def unload(self) -> None:
        unload = getattr(self._predict, "unload", None)
        if unload is not None:
            unload()


def load(key: str, device: str = "cpu", half: bool = False, backend: str = "torch") -> LoadedModel:
    """Carica un modello. Solleva ModelUnavailable se non ci riesce.

    `backend="onnx"` usa l'export in `onnx_dir()` invece dei pesi di HuggingFace.
    """
    if key not in SPECS:
        raise KeyError(f"modello sconosciuto: {key!r}. Disponibili: {sorted(SPECS)}")
    spec = SPECS[key]
    device, half, _ = effective_device(key, device, half, backend)
    if backend == "onnx":
        builder = _load_onnx
    elif backend == "torch":
        builder = BUILDERS[spec.builder]
    else:
        raise ValueError(f"backend sconosciuto: {backend!r}")
    predict = builder(spec, device, half)
    # Se il builder sa quale precisione ha davvero, si usa quella: alcuni
    # checkpoint arrivano in fp16 e la precisione richiesta non e' quella reale.
    dtype = getattr(predict, "actual_dtype", "fp16" if (half and device == "cuda") else "fp32")
    return LoadedModel(spec, predict, device, dtype, backend)


def effective_device(key: str, device: str, half: bool, backend: str = "torch") -> tuple[str, bool, str | None]:
    """Il dispositivo su cui `key` gira davvero, chiesto `device`. Un caricatore che va solo su un
    dispositivo lo dichiara con l'attributo `only_device` (withoutbg: onnxruntime solo CPU); allora
    vince quello, senza mezza precisione, e il terzo valore spiega perche'. Altrimenti torna la
    richiesta com'e' e None. Il backend onnx non passa dai caricatori e resta com'e'."""
    if backend != "onnx" and key in SPECS:
        only = getattr(BUILDERS.get(SPECS[key].builder), "only_device", None)
        if only is not None and only != device:
            return only, False, f"{key} gira solo su {only.upper()}"
    return device, half, None


def pick_device(prefer_cuda: bool = True, force_gpu: bool = False) -> tuple[str, bool, str]:
    """Sceglie device e precisione per il percorso **PyTorch**, spiegando la scelta.

    La logica non e' "c'e' CUDA -> usa CUDA": una Quadro P620 da 4 GB non regge
    Swin-L a 1024 in fp32 (4.8 GB) e ha FP16 a 1/64 del rate, quindi sarebbe piu'
    lenta della CPU. Serve una soglia sulla VRAM e sulla compute capability.

    Quando sceglie la CPU, il backend lo decide `pick_backend`: onnxruntime se c'e'
    l'export. DirectML, che ad agosto sembrava la strada per le GPU piccole, e' stato
    scartato il 2026-10-10 (ONNX-DIRECTML.md): `hr_matting` a 2048 occupa 9,9 GB di
    VRAM e in fp16 da' un alpha sbagliato.

    `force_gpu` (opzione --forza-gpu, Fase 5: "Usa la scheda anche se ha poca memoria")
    salta solo la soglia della VRAM; la scelta della precisione resta la stessa.
    """
    try:
        import torch
    except ImportError:
        return "cpu", False, "torch non installato"

    if not prefer_cuda or not torch.cuda.is_available():
        return "cpu", False, "CUDA non richiesta o non disponibile"
    return decide_device(True, torch.cuda.get_device_properties(0), force_gpu=force_gpu)


def decide_device(cuda_available: bool, props, force_gpu: bool = False) -> tuple[str, bool, str]:
    """La decisione di `pick_device` sulle proprieta' della scheda (name, total_memory in byte,
    major, minor): separata da torch per provarla anche senza GPU."""
    if not cuda_available or props is None:
        return "cpu", False, "CUDA non richiesta o non disponibile"

    vram_gb = props.total_memory / (1024**3)
    # Tensor core (FP16 utile) da Volta/Turing in poi: capability >= 7.0.
    fp16_useful = (props.major, props.minor) >= (7, 0)
    precision = "fp16" if fp16_useful else "fp32 (senza tensor core)"

    if vram_gb < 6.0:
        if force_gpu:
            return (
                "cuda",
                fp16_useful,
                f"{props.name} ha {vram_gb:.1f} GB, sotto la soglia di 6 GB: GPU forzata da --forza-gpu, CUDA {precision}",
            )
        return (
            "cpu",
            False,
            f"{props.name} ha {vram_gb:.1f} GB: sotto la soglia di 6 GB per Swin-L, uso CPU",
        )
    if not fp16_useful:
        return (
            "cuda",
            False,
            f"{props.name} (sm_{props.major}{props.minor}): senza tensor core, CUDA in fp32",
        )
    return "cuda", True, f"{props.name}, {vram_gb:.1f} GB, sm_{props.major}{props.minor}: CUDA fp16"


def pick_backend(key: str, device: str) -> tuple[str, str]:
    """Sceglie il backend per `device` (quello di `pick_device`), spiegando la scelta.

    Con CUDA, PyTorch: 0,13 s di inferenza, ONNX non ha niente da guadagnare. Senza,
    onnxruntime CPU se l'export c'e', altrimenti PyTorch CPU, piu' lento ma completo.
    """
    if device != "cpu":
        return "torch", f"{device}: PyTorch"
    if key in SPECS and getattr(BUILDERS.get(SPECS[key].builder), "only_device", None) is not None:
        return "torch", f"{key}: caricatore proprio, solo {device.upper()}"
    path = onnx_model_path(key)
    if not path.exists():
        return "torch", f"nessun export ONNX in {path.parent}: PyTorch CPU"
    try:
        import importlib.util

        if importlib.util.find_spec("onnxruntime") is None:
            return "torch", "onnxruntime non installato: PyTorch CPU"
    except ValueError:
        return "torch", "onnxruntime non importabile: PyTorch CPU"
    return "onnx", f"CPU: onnxruntime fp32 con {path.name}"
