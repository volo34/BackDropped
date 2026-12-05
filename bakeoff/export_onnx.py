"""Export di un BiRefNet in ONNX, e verifica su CPU e DirectML.

Perche': su PC A (Quadro P620, 4 GB, sm_61) PyTorch non usa la GPU, e l'inferenza
di `birefnet_hr_matting` costa 138 s per foto su CPU, il 69% del tempo di un lotto.
BACKEND-VERDICT.md ha deciso ONNX + DirectML fp16 per le macchine senza CUDA, ma
l'ha misurato solo su `birefnet_lite`, l'unico con un export pronto (onnx-community).
Per `hr_matting` l'export non esiste: va fatto qui.

Come l'ha fatto onnx-community per il lite (letto dal grafo: PyTorch 2.0.1, opset
17, 80 GatherND): esportatore TorchScript, con `deform_conv2d` di torchvision
scomposto in operatori standard da `deform_conv2d_onnx_exporter`. Il decoder di
BiRefNet (ASPPDeformable) ne ha 20, e ONNX non ha un DeformConv che onnxruntime
sappia eseguire su DirectML.

Tre passi, separati perche' ognuno puo' fallire per conto suo:

    python export_onnx.py export --model birefnet_hr_matting   # fp32, ingresso fisso
    python export_onnx.py fp16   --model birefnet_hr_matting   # pesi fp16, I/O fp32
    python export_onnx.py check  --model birefnet_hr_matting   # alpha vs PyTorch + tempi
    python export_onnx.py install --model birefnet_hr_matting  # fp32 dove lo cerca il motore

I file finiscono in cache/onnx/ (ignorata da git: pesano centinaia di MB). `install`
copia l'fp32 in `registry.onnx_dir()` (%LOCALAPPDATA%/removebg/onnx, o
REMOVEBG_ONNX_DIR): e' li' che il motore lo cerca per il backend `onnx`.
"""

from __future__ import annotations

import argparse
import contextlib
import json
import subprocess
import sys
import threading
import time
from pathlib import Path

import numpy as np

from removebg import refine, registry

HERE = Path(__file__).resolve().parent
OUT_DIR = HERE / "cache" / "onnx"
RESULTS = HERE / "results"
# Una foto vera di PPM-100 (ritratto, 15,6 MP): l'alpha va confrontato su contenuto
# reale, perche' un errore numerico si vede sui bordi morbidi, non su una scena piatta.
DEFAULT_PHOTO = HERE / "input_ppm100" / "ppm_00_13179159164_1a4ae8d085_o.png"


def onnx_path(model_key: str, precision: str) -> Path:
    return OUT_DIR / f"{model_key}_{precision}.onnx"


def model_input(image: np.ndarray, res: int) -> np.ndarray:
    """Lo stesso preprocessing di registry._load_transformers_seg: stretch + ImageNet."""
    square, _ = registry._fit_to_square(image, res, "stretch")
    return registry._normalize(square).transpose(2, 0, 1)[None].astype(np.float32)


def sigmoid(x: np.ndarray) -> np.ndarray:
    return 1.0 / (1.0 + np.exp(-x.astype(np.float64)))


# ---------------------------------------------------------------- deform_conv2d


def deform_conv2d_portable(input, offset, weight, bias=None, stride=(1, 1), padding=(0, 0),
                           dilation=(1, 1), mask=None):
    """`torchvision.ops.deform_conv2d` (DCNv2, con maschera) fatto di operatori ONNX
    che DirectML esegue tutti: Floor, Mul, Add, Cast, Gather, MatMul.

    Perche' non `deform_conv2d_onnx_exporter`, che e' quello usato da onnx-community:
    e' scritto per PyTorch 2.0. Su 2.13 cerca `JitScalarType` dove non c'e' piu', e una
    volta corretto quello trova le dimensioni dei tensori a None, perche' l'esportatore
    TorchScript non le propaga piu' fino ai simboli custom. Rattoppare un convertitore
    che dipende da API interne e' una strada senza fondo.

    Perche' non `grid_sample`, che era la prima versione ed e' piu' semplice: DirectML
    (onnxruntime-directml 1.24) **non esegue GridSample**. Misurato sul lite: 300
    GridSample e 605 Cast finivano sulla CPU, meta' del grafo, con le copie GPU<->CPU
    a ogni passaggio.

    La semantica e' quella di torchvision: per l'uscita (i, j) e la posizione k=(ki, kj)
    del kernel si campiona l'input in
        y = i*stride - pad + ki*dil + offset[2k],   x = j*stride - pad + kj*dil + offset[2k+1]
    in bilineare, e un angolo fuori dall'immagine vale zero. I quattro angoli si leggono
    con un Gather su (B*H*W, C).

    **Il conto e' scritto per restare esatto in fp16**, perche' il modello convertito fa
    tutto in fp16. La posizione e' base intera + offset, e le due parti si tengono
    separate: la frazione bilineare dipende solo dall'offset (piccolo, quindi preciso in
    fp16), e l'angolo e' base + floor(offset), un intero esatto in fp16 fino a 2048. Gli
    indici lineari (fino a 512*512) in fp16 non ci stanno: si calcolano in int64, che
    DirectML esegue (verificato con la ricaduta su CPU vietata). La versione ingenua,
    `floor(base + offset)` in fp16, ha risoluzione 0,25 px a 511: e' l'errore che fa
    deviare di 0,039 sui bordi l'export fp16 di onnx-community.

    Si accumula una posizione alla volta (campiona, maschera, MatMul con la fetta di
    pesi di quella posizione) invece di costruire la matrice im2col C*K*H*W intera: con
    un kernel 7x7 sarebbero 49 copie della mappa, e su una P620 da 4 GB non ci stanno.
    Solo un gruppo di offset e nessun gruppo di pesi: e' la configurazione di BiRefNet.
    """
    import torch

    def pair(v):
        return tuple(v) if isinstance(v, (tuple, list)) else (v, v)

    sh, sw = pair(stride)
    ph, pw = pair(padding)
    dh, dw = pair(dilation)
    b, c, h, w = (int(s) for s in input.shape)
    out_ch, c_w, kh, kw = (int(s) for s in weight.shape)
    out_h, out_w = int(offset.shape[2]), int(offset.shape[3])
    if c_w != c or int(offset.shape[1]) != 2 * kh * kw:
        raise NotImplementedError("solo un gruppo di offset e nessun gruppo di pesi")

    dtype = input.dtype
    x_flat = input.permute(0, 2, 3, 1).reshape(b * h * w, c)
    batch_base = (torch.arange(b, dtype=torch.int64) * (h * w)).view(b, 1, 1)
    ys = (torch.arange(out_h, dtype=dtype) * sh - ph).view(1, out_h, 1)
    xs = (torch.arange(out_w, dtype=dtype) * sw - pw).view(1, 1, out_w)

    def corner(yc, xc, weight_c):
        """Il contributo di un angolo: valore letto con Gather, pesato, zero se fuori.
        `yc`, `xc` sono interi esatti tenuti in float; l'indice lineare e' in int64."""
        inside = (yc >= 0) & (yc <= h - 1) & (xc >= 0) & (xc <= w - 1)
        yi = yc.clamp(0, h - 1).to(torch.int64)
        xi = xc.clamp(0, w - 1).to(torch.int64)
        idx = batch_base + yi * w + xi
        v = x_flat.index_select(0, idx.reshape(-1)).view(b, out_h, out_w, c)
        return v * (weight_c * inside.to(dtype)).unsqueeze(-1)

    out = None  # canali in fondo: (B, out_h, out_w, out_ch)
    for ki in range(kh):
        for kj in range(kw):
            k = ki * kw + kj
            off_y = offset[:, 2 * k]
            off_x = offset[:, 2 * k + 1]
            fy = torch.floor(off_y)
            fx = torch.floor(off_x)
            ly, lx = off_y - fy, off_x - fx
            y0 = ys + ki * dh + fy
            x0 = xs + kj * dw + fx
            hy, hx = 1.0 - ly, 1.0 - lx
            v = (corner(y0, x0, hy * hx) + corner(y0, x0 + 1, hy * lx)
                 + corner(y0 + 1, x0, ly * hx) + corner(y0 + 1, x0 + 1, ly * lx))
            if mask is not None:
                v = v * mask[:, k].unsqueeze(-1)
            contrib = v @ weight[:, :, ki, kj].t()
            out = contrib if out is None else out + contrib
    if bias is not None:
        out = out + bias
    return out.permute(0, 3, 1, 2)


def cmd_selftest(args) -> int:
    """La sostituzione deve coincidere con torchvision, sulle configurazioni di BiRefNet."""
    import torch
    from torchvision.ops import deform_conv2d

    torch.manual_seed(0)
    worst = 0.0
    for k in (1, 3, 7):
        for h, w in ((16, 16), (32, 24), (64, 64)):
            x = torch.randn(2, 8, h, w)
            weight = torch.randn(5, 8, k, k)
            bias = torch.randn(5)
            # Offset grandi: devono cadere anche fuori dall'immagine, dove conta il
            # trattamento degli angoli.
            offset = torch.randn(2, 2 * k * k, h, w) * 4.0
            mask = torch.rand(2, k * k, h, w) * 2.0
            ref = deform_conv2d(x, offset, weight, bias=bias, padding=k // 2, mask=mask)
            ours = deform_conv2d_portable(x, offset, weight, bias=bias, padding=k // 2, mask=mask)
            diff = float((ref - ours).abs().max())
            rel = diff / float(ref.abs().max())
            worst = max(worst, rel)
            print(f"  k={k} {h}x{w}: diff max {diff:.2e} (relativa {rel:.2e})")
    ok = worst < 1e-5
    print(f"{'ok' if ok else 'FAIL'}: differenza relativa massima {worst:.2e}")
    return 0 if ok else 1


# ---------------------------------------------------------------- export


def cmd_export(args) -> int:
    import torch
    from transformers import AutoModelForImageSegmentation

    spec = registry.SPECS[args.model]
    res = spec.res

    print(f"carico {spec.repo} in fp32 su CPU...", flush=True)
    model = AutoModelForImageSegmentation.from_pretrained(spec.repo, revision=spec.revision, trust_remote_code=True)
    # Alcuni checkpoint (HR-matting) sono pubblicati in fp16: si esporta in fp32 e la
    # conversione a fp16 e' un passo a parte, controllato.
    model.eval().float()

    # DeformableConv2d chiama `deform_conv2d` come nome globale del modulo remoto:
    # sostituirlo li' basta a farlo esportare con operatori standard.
    remote = sys.modules[type(model).__module__]
    if not hasattr(remote, "deform_conv2d"):
        raise RuntimeError(f"{remote.__name__} non usa deform_conv2d: il codice remoto e' cambiato")
    remote.deform_conv2d = deform_conv2d_portable

    class FinalMap(torch.nn.Module):
        """Solo la mappa finale, come registry.predict: l'ultima della lista."""

        def __init__(self, inner):
            super().__init__()
            self.inner = inner

        def forward(self, x):
            out = self.inner(x)
            logits = out[-1] if isinstance(out, (list, tuple)) else out
            if isinstance(logits, (list, tuple)):
                logits = logits[-1]
            return logits

    wrapped = FinalMap(model).eval()
    dummy = torch.from_numpy(model_input(np.random.default_rng(0).random((res, res, 3), dtype=np.float32), res))

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    out = onnx_path(args.model, "fp32")
    print(f"export a {res}x{res}, opset 17 -> {out}", flush=True)
    t = time.perf_counter()
    with torch.no_grad():
        torch.onnx.export(
            wrapped,
            (dummy,),
            str(out),
            input_names=["input_image"],
            output_names=["output_logits"],
            opset_version=17,
            do_constant_folding=True,
            dynamo=False,
        )
    print(f"export in {time.perf_counter() - t:.0f} s, {out.stat().st_size / 1e6:.0f} MB")

    import onnx

    onnx.checker.check_model(str(out))
    print("onnx.checker: ok")
    return 0


# ---------------------------------------------------------------- fp16


def cmd_fp16(args) -> int:
    convert_fp16(onnx_path(args.model, "fp32"), onnx_path(args.model, "fp32_folded"),
                 onnx_path(args.model, "fp16"))
    return 0


def convert_fp16(src: Path, folded: Path, dst: Path) -> None:
    import onnx
    from onnxconverter_common import float16

    import onnxruntime as ort

    # Prima si ripiega l'aritmetica delle dimensioni. L'esportatore TorchScript lascia
    # nel grafo i calcoli sulle forme delle finestre di Swin (Shape -> Cast -> Div ->
    # Cast), e il convertitore fp16 marca come fp16 l'uscita dei Cast verso float32
    # senza cambiarne l'attributo `to`: onnxruntime rifiuta il grafo con "Type
    # (tensor(float16)) of output arg ... Cast_4 does not match expected type
    # (tensor(float))". Con l'ingresso fisso quei calcoli sono costanti, e le
    # ottimizzazioni BASIC di onnxruntime (indipendenti dal provider) li tolgono:
    # misurato su lite, da 23.696 a 6.276 nodi, nessun Shape ne' Cast rimasto.
    opts = ort.SessionOptions()
    opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_BASIC
    opts.optimized_model_filepath = str(folded)
    opts.log_severity_level = 3
    ort.InferenceSession(str(src), opts, providers=["CPUExecutionProvider"])
    print(f"{src.name} -> {folded.name} -> {dst.name}", flush=True)

    model = onnx.load(str(folded))
    # Tutto in fp16, senza eccezioni: deform_conv2d_portable e' scritta per restare
    # esatta in fp16. (Un node_block_list per tenere in fp32 i suoi 3.300 nodi era la
    # prima idea: il convertitore inserisce i Cast di confine scorrendo tutte le
    # annotazioni del grafo per ogni ingresso, e dopo 25 minuti non aveva finito.)
    # keep_io_types: ingresso e uscita restano float32, con un Cast dentro il grafo,
    # come il model_fp16.onnx di onnx-community. Chi chiama non deve sapere niente.
    # I Cast del grafo originale, prima che il convertitore aggiunga i suoi.
    original_casts = {n.name for n in model.graph.node if n.op_type == "Cast"}
    converted = float16.convert_float_to_float16(model, keep_io_types=True)

    # Il convertitore lascia `to=FLOAT` sui Cast verso float32 che trova nel grafo (da
    # bool o da interi: nel nostro sono le maschere "angolo dentro l'immagine" di
    # deform_conv2d) ma annota la loro uscita come fp16, e onnxruntime rifiuta il grafo.
    # In un grafo fp16 "converti in float" vuol dire "converti in fp16". Solo i Cast
    # originali, pero': quelli che il convertitore aggiunge da se' (intorno agli
    # operatori che lascia in fp32, come Resize, e il Cast finale di keep_io_types)
    # devono restare come sono.
    fixed = 0
    for node in converted.graph.node:
        if node.op_type != "Cast" or node.name not in original_casts:
            continue
        for attr in node.attribute:
            if attr.name == "to" and attr.i == onnx.TensorProto.FLOAT:
                attr.i = onnx.TensorProto.FLOAT16
                fixed += 1
    print(f"{fixed} Cast verso float32 portati a fp16")
    onnx.save(converted, str(dst))
    print(f"{dst.stat().st_size / 1e6:.0f} MB")
    onnx.checker.check_model(str(dst))
    print("onnx.checker: ok")


# ---------------------------------------------------------------- check


class RamGuard:
    """Interrompe il processo se la RAM libera scende sotto una soglia.

    Il 2026-10-09 PC A e' andato in schermata blu (0x10E) durante questa verifica: la
    causa piu' probabile era il driver della P620, ma onnxruntime CPU fp32 a 2048
    girava nello stesso processo di un forward PyTorch a 2048 (~12 GB) senza nessun
    limite. Meglio perdere una misura che la macchina: sotto la soglia si esce subito,
    con un messaggio, e il resto del pacchetto prosegue.
    """

    def __init__(self, min_free_gb: float = 3.0, interval: float = 0.5):
        self.min_free = min_free_gb * 1024**3
        self.interval = interval
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, daemon=True)

    def _run(self):
        import os

        import psutil

        while not self._stop.is_set():
            free = psutil.virtual_memory().available
            if free < self.min_free:
                print(f"INTERROTTO: RAM libera {free / 1024**3:.1f} GB, sotto la soglia di "
                      f"{self.min_free / 1024**3:.1f} GB. Misura abbandonata per non mettere in "
                      f"crisi il sistema.", flush=True)
                os._exit(3)
            self._stop.wait(self.interval)

    def __enter__(self):
        self._thread.start()
        return self

    def __exit__(self, *exc):
        self._stop.set()
        self._thread.join()


class VramSampler:
    """Picco della memoria dedicata della GPU NVIDIA, letto con nvidia-smi.

    Misura la scheda intera, non il processo: va letto contro il valore a riposo.
    DirectML puo' anche sconfinare nella memoria condivisa di sistema, che nvidia-smi
    non vede: un picco vicino al totale va letto come "non ci sta".
    """

    def __init__(self, interval: float = 0.25):
        self.interval = interval
        self.samples: list[int] = []
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, daemon=True)

    @staticmethod
    def read_mib() -> int | None:
        try:
            out = subprocess.run(
                ["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
                capture_output=True, text=True, timeout=5,
            ).stdout.strip().splitlines()
            return int(out[0])
        except Exception:  # noqa: BLE001 — niente nvidia-smi, niente misura
            return None

    def _run(self):
        while not self._stop.is_set():
            v = self.read_mib()
            if v is not None:
                self.samples.append(v)
            self._stop.wait(self.interval)

    def __enter__(self):
        self._thread.start()
        return self

    def __exit__(self, *exc):
        self._stop.set()
        self._thread.join()

    @property
    def peak(self) -> int | None:
        return max(self.samples) if self.samples else None


def torch_reference(model_key: str, tensor: np.ndarray, cache: Path) -> np.ndarray:
    """I logit di PyTorch fp32 su CPU: il riferimento. Su CPU hr_matting costa 138 s,
    quindi si calcolano una volta e si tengono su disco."""
    if cache.exists():
        print(f"riferimento PyTorch da {cache.name}")
        return np.load(cache)
    import torch
    from transformers import AutoModelForImageSegmentation

    spec = registry.SPECS[model_key]
    model = AutoModelForImageSegmentation.from_pretrained(spec.repo, revision=spec.revision, trust_remote_code=True).eval().float()
    print("riferimento PyTorch fp32 su CPU...", flush=True)
    t = time.perf_counter()
    with torch.no_grad():
        out = model(torch.from_numpy(tensor))
    logits = out[-1] if isinstance(out, (list, tuple)) else out
    if isinstance(logits, (list, tuple)):
        logits = logits[-1]
    ref = logits.float().numpy()
    print(f"  {time.perf_counter() - t:.1f} s")
    np.save(cache, ref)
    return ref


def run_onnx(path: Path, provider: str, tensor: np.ndarray, repeat: int, dml_device: int | None = None) -> dict:
    import onnxruntime as ort

    opts = ort.SessionOptions()
    opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    opts.log_severity_level = 3
    rec: dict = {"file": path.name, "provider": provider, "dml_device": dml_device}
    # Su un portatile con due GPU DirectML le numera a modo suo: su PC A device_id 0 e'
    # la Intel integrata e 1 la P620; senza indicazione onnxruntime sceglie la P620.
    ep = (provider, {"device_id": dml_device}) if (provider == "DmlExecutionProvider"
                                                    and dml_device is not None) else provider
    # nvidia-smi solo se si misura una GPU: su una scheda instabile anche interrogarla
    # e' un'interazione col driver che non serve.
    on_gpu = provider != "CPUExecutionProvider"
    rec["vram_idle_mib"] = VramSampler.read_mib() if on_gpu else None
    vram = VramSampler() if on_gpu else contextlib.nullcontext()
    try:
        with RamGuard(), vram:
            t = time.perf_counter()
            sess = ort.InferenceSession(str(path), opts, providers=[ep])
            rec["session_s"] = time.perf_counter() - t
            # Il provider richiesto deve essere quello ATTIVO (STATO.md §4 trappola 4).
            active = list(sess.get_providers())
            rec["active_providers"] = active
            if active[0] != provider:
                rec["error"] = f"RICADUTA SILENZIOSA: richiesto {provider}, attivi {active}"
                return rec
            name = sess.get_inputs()[0].name
            timings = []
            out = None
            for _ in range(repeat):
                t = time.perf_counter()
                out = sess.run(None, {name: tensor})[0]
                timings.append(time.perf_counter() - t)
        rec["vram_peak_mib"] = vram.peak if on_gpu else None
    except UnicodeDecodeError:
        # onnxruntime passa a Python il messaggio del driver nella code page di Windows
        # (italiano, con accenti) e pybind non lo sa decodificare: il testo e' perso.
        # Visto sulla P620 surriscaldata, insieme a errori nvlddmkm nel registro eventi.
        rec["error"] = "errore del device con messaggio illeggibile (vedi registro eventi di Windows)"
        return rec
    except Exception as exc:  # noqa: BLE001
        rec["error"] = f"{type(exc).__name__}: {str(exc)[:500]}"
        return rec
    # Un device in difficolta' puo' restituire zeri senza sollevare niente: misurato sulla
    # P620 a 139 MHz, 1.048.576 logit su 1.048.576 a zero. Non e' un risultato.
    if out is None or not np.isfinite(out).all() or not np.any(out):
        rec["error"] = "uscita tutta a zero o non finita: il device ha fallito in silenzio"
        return rec
    rec["timings_s"] = timings
    rec["logits"] = out
    return rec


def compare(ref_logits: np.ndarray, logits: np.ndarray) -> dict:
    a_ref = sigmoid(ref_logits).squeeze()
    a = sigmoid(logits).squeeze()
    diff = np.abs(a - a_ref)
    soft = (a_ref > 0.02) & (a_ref < 0.98)
    return {
        "alpha_max_abs_diff": float(diff.max()),
        "alpha_mean_abs_diff": float(diff.mean()),
        "alpha_mean_abs_diff_soft": float(diff[soft].mean()) if soft.any() else None,
        "fg_frac_ref": float((a_ref > 0.5).mean()),
        "fg_frac": float((a > 0.5).mean()),
    }


def cmd_check(args) -> int:
    spec = registry.SPECS[args.model]
    image, _, _ = refine.load_image(str(args.photo))
    tensor = model_input(image, spec.res)
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    ref = torch_reference(args.model, tensor, OUT_DIR / f"{args.model}_{args.photo.stem}_torch_logits.npy")

    configs = []
    for precision in args.precisions.split(","):
        for provider in args.providers.split(","):
            configs.append((precision, {"cpu": "CPUExecutionProvider", "dml": "DmlExecutionProvider"}[provider]))

    results = []
    for precision, provider in configs:
        path = onnx_path(args.model, precision)
        if not path.exists():
            print(f"--- {precision} / {provider}: manca {path.name}")
            continue
        print(f"--- {precision} / {provider} ---", flush=True)
        rec = run_onnx(path, provider, tensor, args.repeat, args.dml_device)
        rec["precision"] = precision
        if "error" in rec:
            print(f"  ERRORE: {rec['error']}")
        else:
            rec.update(compare(ref, rec.pop("logits")))
            t = rec["timings_s"]
            print(
                f"  sessione {rec['session_s']:.1f} s, prima {t[0]:.2f} s, "
                f"poi {min(t[1:]) if len(t) > 1 else t[0]:.2f} s | "
                f"VRAM a riposo {rec['vram_idle_mib']} MiB, picco {rec['vram_peak_mib']} MiB"
            )
            print(
                f"  alpha vs PyTorch: max {rec['alpha_max_abs_diff']:.5f}, media "
                f"{rec['alpha_mean_abs_diff']:.6f}, media sui bordi morbidi "
                f"{rec['alpha_mean_abs_diff_soft']:.5f} | FG {rec['fg_frac'] * 100:.2f}% "
                f"(PyTorch {rec['fg_frac_ref'] * 100:.2f}%)"
            )
        results.append(rec)

    RESULTS.mkdir(exist_ok=True)
    out = RESULTS / f"onnx_check_{args.model}.json"
    out.write_text(json.dumps({"date": time.strftime("%Y-%m-%d %H:%M"), "photo": args.photo.name,
                               "results": results}, indent=2), encoding="utf-8")
    print(f"\nrisultati in {out}")
    return 0


def cmd_install(args) -> int:
    import os
    import shutil

    src = onnx_path(args.model, "fp32")
    if not src.exists():
        print(f"manca {src}: prima `export --model {args.model}`")
        return 1
    dst = registry.onnx_model_path(args.model)
    dst.parent.mkdir(parents=True, exist_ok=True)
    # Copia e poi rinomina: un motore che parte a meta' copia non deve trovare un
    # file troncato con il nome giusto.
    tmp = dst.with_name(dst.name + ".tmp")
    shutil.copyfile(src, tmp)
    os.replace(tmp, dst)
    print(f"{src.name} -> {dst} ({dst.stat().st_size / 1e6:.0f} MB)")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("step", choices=["selftest", "export", "fp16", "check", "install"])
    ap.add_argument("--model", default="birefnet_hr_matting")
    ap.add_argument("--photo", type=Path, default=DEFAULT_PHOTO)
    ap.add_argument("--providers", default="dml,cpu")
    ap.add_argument("--dml-device", type=int, default=None,
                    help="device_id di DirectML (su PC A: 0 = Intel integrata, 1 = P620)")
    ap.add_argument("--precisions", default="fp16,fp32")
    ap.add_argument("--repeat", type=int, default=3)
    args = ap.parse_args()
    return {"selftest": cmd_selftest, "export": cmd_export, "fp16": cmd_fp16,
            "check": cmd_check, "install": cmd_install}[args.step](args)


if __name__ == "__main__":
    sys.exit(main())
