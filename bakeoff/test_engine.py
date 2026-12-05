"""Test del motore `python -m removebg`, da fuori, come lo usera' l'app C#.

Lancia il motore come processo figlio e legge gli eventi dallo stdout, quindi
verifica il contratto e non l'implementazione:

1. ogni riga dello stdout e' JSON valido, e la sequenza di eventi e' completa;
2. un file rotto produce `file_error` e non ferma il lotto;
3. l'output esistente viene sovrascritto, e non resta nessun `.tmp`;
4. EXIF e ICC sopravvivono e il PNG e' RGBA a 16 bit;
5. l'annullamento durante `cf` non lascia file parziali e non tocca l'output
   precedente, e i file non ancora iniziati risultano annullati;
6. il PNG del motore e' **identico bit per bit** a quello di `run_bakeoff.py
   --save-full` con la stessa configurazione, con `none` e con `cf`;
7. con `--backend auto` su CPU il motore usa l'export ONNX se c'e' (qui
   `cache/onnx/`, via REMOVEBG_ONNX_DIR) e PyTorch se non c'e', e l'alpha ONNX
   coincide con quello PyTorch.

I gruppi 1-6 forzano `--backend torch`: il riferimento di `run_bakeoff.py` e' PyTorch,
e il loro esito non deve dipendere da quali export sono installati sulla macchina.

Usa `birefnet_lite` (opzione `--model` del motore) per non pagare minuti di
inferenza di `hr_matting` su CPU: il contratto non dipende dal modello.

    python test_engine.py
"""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

# I messaggi attesi sono in italiano: la lingua dei testi (removebg/testi.py) si fissa prima di
# importare il motore, e i processi figli la ereditano. I testi in inglese: test_lingua.
os.environ["BACKDROPPED_LANG"] = "it"

import cv2  # noqa: E402
import numpy as np  # noqa: E402

HERE = Path(__file__).resolve().parent
# Una foto vera (capelli mossi, Pexels): serve contenuto reale perche' il modello
# produca una banda incerta vera e `cf` abbia lavoro da fare.
REAL_PHOTO = HERE / "input" / "px_mosso_capelli_18310972.jpg"
SYNTH_PHOTO = HERE / "input_synth" / "02_velo_trasparente.png"
MODEL = "birefnet_lite"


def check(name: str, condition: bool, detail: str = "") -> bool:
    print(f"  [{'ok' if condition else 'FAIL'}] {name}{f'  ({detail})' if detail else ''}")
    return bool(condition)


def _make_small_jpeg(dst: Path, long_side: int = 1600) -> tuple[bytes, bytes]:
    """La foto vera ridotta, salvata come JPEG con EXIF e ICC noti."""
    from PIL import Image, ImageCms

    with Image.open(REAL_PHOTO) as im:
        im = im.convert("RGB")
        im.thumbnail((long_side, long_side), Image.LANCZOS)
        exif = Image.Exif()
        exif[0x010F] = "RemoveBackground"  # Make
        exif[0x0110] = "TestEngine"  # Model
        icc = ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes()
        im.save(dst, format="JPEG", exif=exif.tobytes(), icc_profile=icc, quality=95)
    return exif.tobytes(), icc


def run_engine(files: list[Path], preset: str, log: Path, cancel_when=None, backend: str = "torch",
               device: str = "auto", env: dict | None = None,
               files_from: Path | None = None, send_when=None,
               extra: list[str] | None = None) -> tuple[list[dict], list[str], int]:
    """Lancia il motore. `send_when(evento)` -> la riga da mandare su stdin (o None);
    `cancel_when(evento)` -> True e' la scorciatoia per mandare `cancel`. Si manda una riga sola."""
    if cancel_when is not None:
        def send_when(ev, _cancel=cancel_when):  # noqa: F811 — cancel_when poggia su send_when
            return "cancel" if _cancel(ev) else None
    cmd = [sys.executable, "-m", "removebg", "--preset", preset, "--model", MODEL,
           "--backend", backend, "--device", device, *(extra or [])]
    if files_from is not None:
        cmd += ["--files-from", str(files_from)]
    cmd += [*map(str, files)]
    events: list[dict] = []
    bad_lines: list[str] = []
    with open(log, "w", encoding="utf-8") as err:
        proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=err,
                                text=True, encoding="ascii", env=env)
        assert proc.stdout is not None and proc.stdin is not None
        sent = False
        for line in proc.stdout:
            try:
                ev = json.loads(line)
            except json.JSONDecodeError:
                bad_lines.append(line.rstrip("\n"))
                continue
            events.append(ev)
            if send_when is not None and not sent:
                command = send_when(ev)
                if command is not None:
                    proc.stdin.write(command + "\n")
                    proc.stdin.flush()
                    sent = True
        proc.stdin.close()
        code = proc.wait()
    return events, bad_lines, code


def _kinds(events: list[dict]) -> list[str]:
    return [e["event"] for e in events]


def test_batch(tmp: Path) -> bool:
    print("Lotto di 3 file: uno buono, uno rotto, uno buono; output gia' esistente")
    good_a = tmp / "a.jpg"
    _make_small_jpeg(good_a)
    broken = tmp / "rotto.jpg"
    broken.write_bytes(b"questo non e' un jpeg")
    good_b = tmp / "b.png"
    shutil.copy(SYNTH_PHOTO, good_b)

    stale = tmp / "a_cutout.png"
    stale.write_bytes(b"vecchio cutout")

    events, bad, code = run_engine([good_a, broken, good_b], "veloce", tmp / "batch.log")
    ok = check("stdout solo JSON", not bad, f"{len(bad)} righe non JSON: {bad[:2]}")
    kinds = _kinds(events)
    ok &= check("prima start, ultimo done", kinds[:1] == ["start"] and kinds[-1:] == ["done"], str(kinds[:3]))
    ok &= check("modello caricato una volta", kinds.count("model_ready") == 1)
    ok &= check("3 file_start", kinds.count("file_start") == 3)

    terminal = {e["index"]: e["event"] for e in events if e["event"] in ("file_done", "file_error", "file_cancelled")}
    ok &= check("esito per file", terminal == {0: "file_done", 1: "file_error", 2: "file_done"}, str(terminal))
    # Il messaggio finisce sulla riga dell'app: in italiano, senza tipo Python ne' repr del percorso.
    message = next((e.get("message", "") for e in events if e["event"] == "file_error"), "")
    ok &= check("file rotto: messaggio leggibile", message == "Il file non è un'immagine valida oppure è danneggiato.", message)
    progress_idx = {e["index"] for e in events if e["event"] == "progress"}
    ok &= check("progress con indice del file", progress_idx <= {0, 1, 2} and {0, 2} <= progress_idx, str(progress_idx))
    done = events[-1] if events else {}
    ok &= check("done conta 2 ok e 1 fallito", done.get("ok") == 2 and done.get("failed") == 1, str(done))
    ok &= check("codice di uscita 1 (un file fallito)", code == 1, str(code))

    ok &= check("output vecchio sovrascritto", stale.read_bytes() != b"vecchio cutout")
    ok &= check("nessun .tmp rimasto", not list(tmp.glob("*.tmp")), str(list(tmp.glob("*.tmp"))))

    arr = cv2.imread(str(stale), cv2.IMREAD_UNCHANGED)
    ok &= check("RGBA 16 bit", arr is not None and arr.dtype == np.uint16 and arr.shape[2] == 4,
                "illeggibile" if arr is None else f"{arr.dtype} {arr.shape}")
    raw = stale.read_bytes()
    ok &= check("chunk iCCP ed eXIf presenti", b"iCCP" in raw and b"eXIf" in raw)
    return bool(ok)


def test_cancel(tmp: Path) -> bool:
    print("Annullamento durante cf")
    photo = tmp / "grande.jpg"
    shutil.copy(REAL_PHOTO, photo)
    second = tmp / "secondo.png"
    shutil.copy(SYNTH_PHOTO, second)
    previous = tmp / "grande_cutout.png"
    previous.write_bytes(b"cutout precedente")

    # Si annulla all'ingresso nello stadio di raffinamento: `cf` interroga
    # should_cancel prima del primo tile, quindi l'annullamento passa dentro cf.
    events, bad, code = run_engine(
        [photo, second], "massima", tmp / "cancel.log",
        cancel_when=lambda e: e["event"] == "progress" and e.get("stage") == "refine",
    )
    ok = check("stdout solo JSON", not bad, str(bad[:2]))
    terminal = {e["index"]: e["event"] for e in events if e["event"] in ("file_done", "file_error", "file_cancelled")}
    ok &= check("entrambi annullati", terminal == {0: "file_cancelled", 1: "file_cancelled"}, str(terminal))
    ok &= check("il secondo non e' nemmeno iniziato",
                not any(e["event"] == "file_start" and e["index"] == 1 for e in events))
    stages = [e.get("stage") for e in events if e["event"] == "progress" and e["index"] == 0]
    ok &= check("annullato dentro refine, prima di foreground", "foreground" not in stages, str(stages))
    ok &= check("output precedente intatto", previous.read_bytes() == b"cutout precedente")
    ok &= check("nessun cutout del secondo", not (tmp / "secondo_cutout.png").exists())
    ok &= check("nessun .tmp rimasto", not list(tmp.glob("*.tmp")))
    done = events[-1] if events else {}
    ok &= check("done conta 2 annullati", done.get("cancelled") == 2, str(done))
    ok &= check("codice di uscita 1", code == 1, str(code))
    return bool(ok)


def test_bit_identical(tmp: Path) -> bool:
    print("Identita' bit per bit con il banco di prova")
    ok = True
    src_dir = tmp / "src"
    src_dir.mkdir()
    photo = src_dir / "a.jpg"
    _make_small_jpeg(photo)

    # Il riferimento: run_bakeoff con --save-full, stesso modello, nessun cap.
    out_dir = tmp / "bakeoff_out"
    proc = subprocess.run(
        [sys.executable, str(HERE / "run_bakeoff.py"), "--input", str(src_dir), "--out", str(out_dir),
         "--results", str(tmp / "bakeoff_results"), "--models", MODEL, "--refine", "none,cf", "--save-full"],
        cwd=HERE, capture_output=True, text=True,
    )
    ok &= check("run_bakeoff riuscito", proc.returncode == 0, proc.stderr[-500:])

    for preset, method in (("veloce", "none"), ("massima", "cf")):
        work = tmp / f"engine_{preset}"
        work.mkdir()
        shutil.copy(photo, work / "a.jpg")
        events, bad, code = run_engine([work / "a.jpg"], preset, tmp / f"ident_{preset}.log")
        ok &= check(f"{preset}: motore riuscito", code == 0 and not bad, f"codice {code}")
        ours = work / "a_cutout.png"
        ref = out_dir / "a" / f"{MODEL}__{method}" / "cutout_16bit.png"
        same = ours.exists() and ref.exists() and ours.read_bytes() == ref.read_bytes()
        ok &= check(f"{preset} ({method}): PNG identico a run_bakeoff", same,
                    f"motore {ours.stat().st_size if ours.exists() else '-'} B, "
                    f"banco {ref.stat().st_size if ref.exists() else '-'} B")
    return bool(ok)


def test_onnx_backend(tmp: Path) -> bool:
    print("Backend ONNX su CPU: scelta automatica, ricaduta, alpha come PyTorch")
    import os

    from removebg import registry

    onnx_dir = HERE / "cache" / "onnx"
    if not (onnx_dir / f"{MODEL}_fp32.onnx").exists():
        print(f"  [salto] manca {onnx_dir / f'{MODEL}_fp32.onnx'}: "
              f"`python export_onnx.py export --model {MODEL}`")
        return True

    photo = tmp / "a.jpg"
    _make_small_jpeg(photo)
    ok = True
    alphas = {}
    for label, directory in (("onnx", onnx_dir), ("torch", tmp / "vuota")):
        work = tmp / label
        work.mkdir()
        shutil.copy(photo, work / "a.jpg")
        env = {**os.environ, registry.ONNX_DIR_ENV: str(directory)}
        events, bad, code = run_engine([work / "a.jpg"], "veloce", tmp / f"{label}.log",
                                       backend="auto", device="cpu", env=env)
        start = next((e for e in events if e["event"] == "start"), {})
        ok &= check(f"export {'presente' if label == 'onnx' else 'assente'}: backend {label}",
                    start.get("backend") == label, start.get("backend_reason", "nessun start"))
        ok &= check(f"{label}: motore riuscito", code == 0 and not bad, f"codice {code}")
        arr = cv2.imread(str(work / "a_cutout.png"), cv2.IMREAD_UNCHANGED)
        if arr is not None:
            alphas[label] = arr[..., 3].astype(np.float64) / 65535.0
    if len(alphas) == 2:
        diff = np.abs(alphas["onnx"] - alphas["torch"])
        soft = (alphas["torch"] > 0.02) & (alphas["torch"] < 0.98)
        # All'uscita del modello lo scarto e' < 1e-4 ovunque (ONNX-CPU.md). Il massimo
        # dopo la pipeline no: fuori dalla banda refine forza l'alpha a 0 o 1 con una
        # soglia sull'alpha grezzo, e un pixel a cavallo della soglia scatta da una
        # parte con un backend e dall'altra con l'altro (misurato: 1 pixel su 1,7 M, 0,012).
        jumps = int((diff > 1 / 255).sum())
        ok &= check("alpha ONNX come PyTorch", jumps <= diff.size * 1e-4 and diff[soft].mean() < 1e-4,
                    f"oltre 1/255: {jumps} pixel su {diff.size}, media sui bordi {diff[soft].mean():.7f}")
    return bool(ok)


def test_files_from_and_tmp(tmp: Path) -> bool:
    print("--files-from (UTF-8 con BOM, riga vuota), .tmp residuo, cutout bloccato")
    good = tmp / "foto d'estate è.jpg"
    _make_small_jpeg(good)
    broken = tmp / "rotto.jpg"
    broken.write_bytes(b"questo non e' un jpeg")
    leftover = tmp / "rotto_cutout.png.tmp"
    leftover.write_bytes(b"residuo")
    # Un JPEG valido: il motore deve arrivare fino allo stadio `save`, dove il
    # cutout aperto da un altro programma blocca la rinomina.
    locked = tmp / "bloccato.jpg"
    _make_small_jpeg(locked)
    locked_out = tmp / "bloccato_cutout.png"
    locked_out.write_bytes(b"tenuto aperto")
    missing = tmp / "sparita.jpg"

    listing = tmp / "elenco.txt"
    listing.write_text(f"{good}\n\n{broken}\n{locked}\n{missing}\n", encoding="utf-8-sig")

    with open(locked_out, "rb") as held:
        events, bad, code = run_engine([], "veloce", tmp / "files_from.log", files_from=listing)
        still_there = held.read() == b"tenuto aperto"

    kinds = _kinds(events)
    ok = check("stdout solo JSON", not bad, f"{len(bad)} righe non JSON: {bad[:2]}")
    ok &= check("4 file_start (la riga vuota e' ignorata)", kinds.count("file_start") == 4, str(kinds.count("file_start")))
    terminal = {e["index"]: e for e in events if e["event"] in ("file_done", "file_error", "file_cancelled")}
    ok &= check("esito per file", {i: e["event"] for i, e in terminal.items()}
                == {0: "file_done", 1: "file_error", 2: "file_error", 3: "file_error"},
                str({i: e["event"] for i, e in terminal.items()}))
    ok &= check("cutout con nome non ASCII scritto", (tmp / "foto d'estate è_cutout.png").exists())
    ok &= check("nessun .tmp rimasto", not list(tmp.glob("*.tmp")), str(list(tmp.glob("*.tmp"))))
    message = terminal.get(2, {}).get("message", "")
    ok &= check("cutout bloccato: messaggio chiaro, senza tipo Python",
                message == "Impossibile salvare bloccato_cutout.png: il file è aperto in un altro programma. Chiudilo e riprova.", message)
    ok &= check("cutout bloccato: file aperto intatto", still_there and locked_out.read_bytes() == b"tenuto aperto")
    message = terminal.get(3, {}).get("message", "")
    ok &= check("file sparito: messaggio leggibile", message == "File non trovato. Potrebbe essere stato spostato o eliminato.", message)
    done = events[-1] if events else {}
    ok &= check("done conta 1 ok e 3 falliti", done.get("ok") == 1 and done.get("failed") == 3, str(done))
    ok &= check("codice di uscita 1", code == 1, str(code))
    return bool(ok)


def test_skip(tmp: Path) -> bool:
    print("skip <indice>: file in attesa, in corso, gia' finito")
    photos = []
    for name in ("a.jpg", "b.jpg", "c.jpg"):
        p = tmp / name
        _make_small_jpeg(p, long_side=600)
        photos.append(p)

    def outcomes(events: list[dict]) -> dict:
        return {e["index"]: e["event"] for e in events
                if e["event"] in ("file_done", "file_error", "file_cancelled")}

    # In attesa: si salta il file 1 mentre il motore lavora sullo 0.
    events, bad, code = run_engine(
        photos, "veloce", tmp / "skip_wait.log", backend="torch",
        send_when=lambda e: "skip 1" if e["event"] == "file_start" and e["index"] == 0 else None)
    got = outcomes(events)
    ok = check("in attesa: stdout solo JSON", not bad, str(bad[:2]))
    ok &= check("in attesa: esiti", got == {0: "file_done", 1: "file_cancelled", 2: "file_done"}, str(got))
    ok &= check("in attesa: nessun file_start per 1",
                not any(e["event"] == "file_start" and e["index"] == 1 for e in events))
    ok &= check("in attesa: nessun cutout di b", not (tmp / "b_cutout.png").exists())
    done = events[-1] if events else {}
    ok &= check("in attesa: done conta 1 annullato", done.get("cancelled") == 1, str(done))
    ok &= check("in attesa: codice 1", code == 1, str(code))
    for p in tmp.glob("*_cutout.png*"):
        p.unlink()

    # In corso: si salta il file 0 durante l'inferenza.
    events, bad, code = run_engine(
        photos, "veloce", tmp / "skip_run.log", backend="torch",
        send_when=lambda e: "skip 0" if (e["event"] == "progress" and e["index"] == 0
                                         and e.get("stage") == "inference") else None)
    got = outcomes(events)
    ok &= check("in corso: esiti", got == {0: "file_cancelled", 1: "file_done", 2: "file_done"}, str(got))
    ok &= check("in corso: nessun cutout e nessun .tmp di a",
                not (tmp / "a_cutout.png").exists() and not (tmp / "a_cutout.png.tmp").exists())
    ok &= check("in corso: codice 1", code == 1, str(code))
    for p in tmp.glob("*_cutout.png*"):
        p.unlink()

    # Gia' finito: lo skip di un file concluso non fa nulla.
    events, bad, code = run_engine(
        photos, "veloce", tmp / "skip_done.log", backend="torch",
        send_when=lambda e: "skip 0" if e["event"] == "file_start" and e["index"] == 1 else None)
    got = outcomes(events)
    ok &= check("gia' finito: esiti", got == {0: "file_done", 1: "file_done", 2: "file_done"}, str(got))
    ok &= check("gia' finito: nessun file_cancelled", "file_cancelled" not in _kinds(events))
    ok &= check("gia' finito: codice 0", code == 0, str(code))
    return bool(ok)


def test_messages(tmp: Path) -> bool:
    """I testi di file_error e fatal sono frasi per l'utente: niente tipo Python ne' repo."""
    import io
    from contextlib import redirect_stderr

    from removebg import __main__ as engine

    from removebg import pipeline, registry

    class OutOfMemoryError(RuntimeError):  # come torch.OutOfMemoryError / torch.cuda.OutOfMemoryError
        pass

    def onnx_missing():
        try:
            try:
                import onnxruntime_che_non_esiste  # noqa: F401
            except ImportError as inner:
                inner.name = "onnxruntime"
                raise registry.ModelUnavailable(f"onnxruntime non installato: {inner}") from inner
        except registry.ModelUnavailable as e:
            return e

    err = io.StringIO()
    with redirect_stderr(err):
        mem = engine._file_error_message(MemoryError())
        gpu_mem = engine._file_error_message(OutOfMemoryError("CUDA out of memory. Tried to allocate 2 GiB"))
        old_gpu_mem = engine._file_error_message(RuntimeError("CUDA out of memory. Tried to allocate"))
        other = engine._file_error_message(KeyError("x"))
        lib = engine._file_error_message(RuntimeError("CUDA error: an illegal memory access"))
        plain = engine._file_error_message(pipeline.UserError("gia' scritto per l'utente"))
        net = engine._fatal_message(OSError("ConnectionError: Max retries exceeded"), "normale")
        gen = engine._fatal_message(OSError("ZhengPeng7/BiRefNet_HR-matting: file rotto"), "massima")
        onnx_gone = engine._fatal_message(onnx_missing(), "normale")
        onnx_export = engine._fatal_message(
            registry.ModelUnavailable("x.onnx non esiste: va esportato con bakeoff/export_onnx.py (export, poi install)"), "normale")
        onnx_other = engine._fatal_message(registry.ModelUnavailable("onnxruntime ha attivato ['CUDA'], non la CPU"), "normale")
        fatal_mem = engine._fatal_message(OutOfMemoryError("CUDA out of memory"), "massima")
    advice = "Memoria insufficiente per questa foto. Chiudi altri programmi o scegli una qualità più bassa."
    generic = "Errore imprevisto. Dettagli nel log."
    ok = check("MemoryError", mem == advice, mem)
    ok &= check("OOM della GPU (torch.OutOfMemoryError)", gpu_mem == advice, gpu_mem)
    ok &= check("OOM della GPU (RuntimeError vecchio stile)", old_gpu_mem == advice, old_gpu_mem)
    ok &= check("errore imprevisto senza tipo Python", other == generic, other)
    ok &= check("RuntimeError di una libreria: generico, non grezzo", lib == generic, lib)
    ok &= check("UserError passa com'e'", plain == "gia' scritto per l'utente", plain)
    ok &= check("fatal di rete", net == "Impossibile scaricare i file necessari. "
                "Controlla la connessione a Internet e riprova.", net)
    ok &= check("fatal generico: nome della qualita', nessuna causa inventata",
                gen == "Impossibile preparare la qualità Alta. Dettagli nel log.", gen)
    ok &= check("fatal onnxruntime non importabile", onnx_gone == "File dell'app mancanti. Reinstalla l'app.", onnx_gone)
    ok &= check("fatal export onnx mancante", onnx_export == "File dell'app mancanti. Reinstalla l'app.", onnx_export)
    ok &= check("fatal onnx con altro guasto: generico",
                onnx_other == "Impossibile preparare la qualità Media. Dettagli nel log.", onnx_other)
    ok &= check("fatal per memoria", fatal_mem.startswith("Memoria insufficiente per preparare la qualità Alta."), fatal_mem)
    log = err.getvalue()
    ok &= check("dettaglio tecnico su stderr", "KeyError" in log and "ZhengPeng7" in log)
    ok &= check("stderr: guasto di libreria con traceback", "CUDA error: an illegal memory access" in log and "Traceback" in log)
    return ok


def test_lingua(tmp: Path) -> bool:
    print("Lingua dei testi: BACKDROPPED_LANG, poi la lingua del sistema; messaggi in inglese")
    import re
    from string import Formatter

    from removebg import __main__ as engine
    from removebg import pipeline, testi

    win = testi._windows_ui_language() if sys.platform == "win32" else None
    ok = check("variabile: en", testi.detect({"BACKDROPPED_LANG": "en"}) == "en")
    ok &= check("variabile: it", testi.detect({"BACKDROPPED_LANG": "it"}) == "it")
    ok &= check("variabile: maiuscole e regione", testi.detect({"BACKDROPPED_LANG": " IT-it "}) == "it"
                and testi.detect({"BACKDROPPED_LANG": "en_US"}) == "en")
    ok &= check("variabile sconosciuta: si guarda il sistema (locale)",
                testi.detect({"BACKDROPPED_LANG": "fr", "LANG": "it_IT.UTF-8"}, "linux") == "it")
    ok &= check("locale non italiano: inglese",
                testi.detect({"LANG": "de_DE.UTF-8"}, "linux") == "en"
                and testi.detect({"LC_ALL": "C"}, "linux") == "en")
    ok &= check("LC_ALL prima di LANG", testi.detect({"LC_ALL": "en_GB", "LANG": "it_IT"}, "linux") == "en")
    if sys.platform == "win32":
        ok &= check("Windows: la lingua dell'interfaccia", win in ("it", "en")
                    and testi.detect({}, "win32") == win and testi.detect({"BACKDROPPED_LANG": ""}, "win32") == win,
                    str(win))

    # Ogni testo in entrambe le lingue, con gli stessi campi e senza a-capo.
    fields = lambda s: sorted(f for _, f, _, _ in Formatter().parse(s) if f)  # noqa: E731
    bad = [k for k, (it, en) in testi._TEXTS.items()
           if not it.strip() or not en.strip() or fields(it) != fields(en) or "\n" in it + en
           or re.search(r"[àèéìòù]", en)]
    ok &= check("tabella completa e coerente", not bad, str(bad))

    old = testi.LANG
    testi.LANG = "en"
    try:
        import io
        from contextlib import redirect_stderr

        with redirect_stderr(io.StringIO()):
            mem = engine._file_error_message(MemoryError())
            other = engine._file_error_message(KeyError("x"))
            gen = engine._fatal_message(OSError("rotto"), "massima")
            net = engine._fatal_message(OSError("ConnectionError: Max retries exceeded"), "normale")
        try:
            pipeline._load(tmp / "manca.jpg")
            missing = ""
        except pipeline.UserError as exc:
            missing = str(exc)
        names = [testi.quality(k) for k in ("veloce", "normale", "massima", "altro")]
    finally:
        testi.LANG = old
    ok &= check("en: memoria", mem == "Not enough memory for this photo. Close other programs or choose a lower quality.", mem)
    ok &= check("en: generico", other == "Unexpected error. See the log for details.", other)
    ok &= check("en: qualita' nel fatal", gen == "Can't prepare High quality. See the log for details.", gen)
    ok &= check("en: rete", net == "Can't download the required files. Check your internet connection and try again.", net)
    ok &= check("en: file sparito", missing == "File not found. It may have been moved or deleted.", missing)
    ok &= check("en: nomi delle qualita'", names == ["Low", "Medium", "High", "altro"], str(names))
    ok &= check("it: nomi delle qualita'", [testi.quality(k) for k in ("veloce", "normale", "massima")]
                == ["Bassa", "Media", "Alta"])

    # Da fuori, come l'app: la variabile arriva al processo del motore.
    cache = tmp / "hub"
    cache.mkdir()
    env = {**_hub_env(cache), "BACKDROPPED_LANG": "en"}
    cat = _fake_catalog(tmp)
    events, _, code = run_command(["rimuovi", "inesistente", "--catalogo", str(cat)], env)
    ok &= check("motore in inglese: chiave fuori catalogo",
                code == 2 and events == [{"event": "fatal", "message": "Model inesistente is not in the catalog."}],
                str(events))
    events, _, code = run_command(["modelli", "--catalogo", str(tmp / "manca.json")], env)
    ok &= check("motore in inglese: catalogo illeggibile",
                code == 2 and events == [{"event": "fatal", "message": "Can't read the model catalog."}], str(events))
    if win is not None:
        env["BACKDROPPED_LANG"] = "fr"
        events, _, _ = run_command(["modelli", "--catalogo", str(tmp / "manca.json")], env)
        expected = {"it": "Il catalogo dei modelli non si può leggere.", "en": "Can't read the model catalog."}[win]
        ok &= check("variabile sconosciuta: la lingua di Windows", events == [{"event": "fatal", "message": expected}],
                    str(events))
    return bool(ok)


def test_catalogo(tmp: Path) -> bool:
    print("Catalogo: voci valide, scartate, preset coerenti, revisioni fissate")
    from removebg import catalogo, registry
    from removebg.presets import PRESETS

    def write(name: str, models: list, version: int = 1) -> Path:
        path = tmp / name
        path.write_text(json.dumps({"versione_schema": version, "aggiornato": "2026-12-01",
                                    "modelli": models}), encoding="utf-8")
        return path

    good = {"chiave": "a", "nome": "A", "caricatore": "transformers_seg", "repo": "x/a",
            "revisione": "0" * 40, "risoluzione": 1024}
    entries = catalogo.load_catalog(write("ok.json", [
        good,
        {**good, "chiave": "senza_rev", "revisione": ""},
        {**good, "chiave": "rev_corta", "revisione": "abc"},
        {**good, "chiave": "senza_rev2", "revisione": None},
        {**good, "chiave": "strano", "caricatore": "non_esiste"},
        {**good, "chiave": "senza_res", "risoluzione": 0},
        {**good, "chiave": "a"},  # chiave ripetuta
        "non un oggetto",
    ]))
    ok = check("restano solo le voci valide", [e.key for e in entries] == ["a"], str([e.key for e in entries]))
    ok &= check("nel_selettore assente = false", entries[0].in_selector is False)

    try:
        catalogo.load_catalog(write("v2.json", [good], version=2))
        raised = False
    except catalogo.CatalogError as exc:
        raised = "versione" in str(exc)
    ok &= check("schema sconosciuto = errore", raised)
    bad = tmp / "rotto.json"
    bad.write_text("{non json", encoding="utf-8")
    try:
        catalogo.load_catalog(bad)
        raised = False
    except catalogo.CatalogError:
        raised = True
    ok &= check("file rotto = errore", raised)

    # Il catalogo incluso: i modelli di oggi, tutti con revisione fissa, e le SPECS ne derivano.
    real = {e.key: e for e in catalogo.load_catalog()}
    expected = {"birefnet_hr_matting", "birefnet_matting", "birefnet_lite", "birefnet_lite_matting",
                "birefnet_dynamic_matting", "lucida", "feynobg", "ben3", "withoutbg", "ben2"}
    ok &= check("catalogo incluso: i 10 modelli", set(real) == expected, str(sorted(real)))
    ok &= check("selettore: tutti e 10",
                {k for k, e in real.items() if e.in_selector} == expected)
    ok &= check("ogni preset usa un modello del catalogo nel selettore",
                all(p.model in real and real[p.model].in_selector for p in PRESETS.values()))
    ok &= check("i caricatori del catalogo sono caricatori del registro",
                set(catalogo.LOADERS) <= set(registry.BUILDERS))
    ok &= check("SPECS dal catalogo: il builder e' il caricatore della voce",
                all(registry.SPECS[k].builder == e.loader for k, e in real.items()))

    # Ogni caricatore: un builder, i pattern di `scarica` e una regola per i file obbligatori
    # (`modelli` lo dice installato solo se ci sono), e ogni file obbligatorio deve essere preso
    # dai pattern, altrimenti `scarica` finirebbe sempre con «download non completo».
    import fnmatch

    for loader in catalogo.LOADERS:
        entry = catalogo.Entry(key="x", name="X", description="", loader=loader, repo="x/x",
                               revision="0" * 40, res=1024, size_mb=0, license="")
        required = catalogo._required_files(entry, tmp / "vuota")
        names = [p.name for p in required or []]
        patterns = catalogo.DOWNLOAD_PATTERNS.get(loader)
        ok &= check(f"{loader}: builder, pattern di download e file obbligatori",
                    loader in registry.BUILDERS and bool(patterns) and bool(names), f"{patterns} {names}")
        ok &= check(f"{loader}: i file obbligatori sono fra quelli scaricati",
                    all(any(fnmatch.fnmatch(n, pat) for pat in patterns or []) for n in names), str(names))

    # withoutBG: i file obbligatori sono quelli che nomina il .onnx.json della revisione (se e'
    # scaricata), e la revisione del catalogo e' quella fissata nel codice incluso.
    from removebg.terzi.withoutbg import models as wbg_models

    wbg = real["withoutbg"]
    ok &= check("withoutbg: repository e revisione del catalogo = codice incluso",
                (wbg.repo, wbg.revision) == (wbg_models.HF_REPO_ID, wbg_models.HF_REVISION))
    sidecar = catalogo.snapshot_dir(wbg) / wbg_models.HF_SIDECAR_FILENAME
    if sidecar.exists():
        side = json.loads(sidecar.read_text(encoding="utf-8"))
        named = {v["file"] for v in side.values() if isinstance(v, dict) and "file" in v}
        fixed = set(catalogo._FIXED_FILES["withoutbg"])
        ok &= check("withoutbg: file obbligatori = reti del .onnx.json + il .onnx.json",
                    fixed == named | {wbg_models.HF_SIDECAR_FILENAME}, f"{sorted(fixed)} vs {sorted(named)}")
    ok &= check("SPECS dal catalogo: repo, risoluzione e revisione",
                all(registry.SPECS[k].repo == e.repo and registry.SPECS[k].res == e.res
                    and registry.SPECS[k].revision == e.revision for k, e in real.items()))
    ok &= check("ogni modello con un repository ha la revisione (anche quelli del banco di prova)",
                all(s.revision for s in registry.SPECS.values() if s.builder != "inspyrenet"))

    # --catalogo: un altro file ricostruisce le SPECS; si ripristina il catalogo incluso.
    registry.set_catalog(write("altro.json", [good]))
    swapped = "a" in registry.SPECS and "birefnet_lite" not in registry.SPECS
    registry.set_catalog()
    ok &= check("set_catalog sostituisce le voci del catalogo", swapped and "birefnet_lite" in registry.SPECS)

    return ok


# ---------------------------------------------------------------- gestione dei modelli

FAKE_REPO = "prova/mini"
FAKE_REV = "ab" * 20
FAKE_FILES = {
    "config.json": json.dumps({"auto_map": {"AutoConfig": "BiRefNet_config.BiRefNetConfig",
                                            "AutoModelForImageSegmentation": "birefnet.BiRefNet"}}).encode(),
    "birefnet.py": b"# modello finto\n",
    "BiRefNet_config.py": b"# config finta\n",
    "model.safetensors": bytes(range(256)) * (4 * 4096),  # 4 MiB
    "README.md": b"non deve essere scaricato\n",
}


class FakeHub:
    """Un finto HuggingFace Hub su 127.0.0.1, per provare `scarica` senza scaricare GB: serve
    i file di FAKE_FILES alla revisione FAKE_REV (la rotta di `snapshot_download`: elenco dei
    file, poi HEAD e GET di ogni file). `model.safetensors` va a piccoli pezzi con una pausa, cosi'
    c'e' il tempo di vedere i progressi e di annullare a meta'. Il motore lo raggiunge con
    HF_ENDPOINT, con la cache in una cartella temporanea e senza xet."""

    def __init__(self, delay_s: float = 0.0):
        import http.server
        import threading

        hub = self
        self.delay_s = delay_s
        self.requests: list[str] = []

        def etag(name: str) -> str:
            return '"' + format(sum(map(ord, name)) * 7919, "040x") + '"'

        class Handler(http.server.BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, *args):  # silenzio
                pass

            def _file(self):
                rev, name = self.path.split("?")[0].split("/resolve/")[1].split("/", 1)
                # Solo la revisione giusta esiste: un download da `main` o da un'altra fallisce.
                return name, (FAKE_FILES.get(name) if rev == FAKE_REV else None)

            def _headers(self, name, length, status=200):
                self.send_response(status)
                self.send_header("Content-Length", str(length))
                self.send_header("ETag", etag(name))
                self.send_header("X-Repo-Commit", FAKE_REV)

            def do_HEAD(self):
                hub.requests.append(f"HEAD {self.path}")
                name, body = self._file()
                if body is None:
                    self.send_response(404)
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                    return
                self._headers(name, len(body))
                self.end_headers()

            def do_GET(self):
                hub.requests.append(f"GET {self.path} Range {self.headers.get('Range')}")
                if self.path.startswith("/api/models/"):
                    if f"/{FAKE_REV}" not in self.path.split("?")[0]:
                        self.send_response(404)
                        self.send_header("Content-Length", "0")
                        self.end_headers()
                        return
                    if "/tree/" in self.path:  # list_repo_tree, usato da snapshot_download
                        payload = [{"type": "file", "path": n, "size": len(b), "oid": etag(n).strip('"')}
                                   for n, b in FAKE_FILES.items()]
                    else:  # model_info
                        siblings = [{"rfilename": n, "size": len(b)} for n, b in FAKE_FILES.items()]
                        payload = {"id": FAKE_REPO, "sha": FAKE_REV, "siblings": siblings}
                    data = json.dumps(payload).encode()
                    self.send_response(200)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(data)))
                    self.end_headers()
                    self.wfile.write(data)
                    return
                name, body = self._file()
                if body is None:
                    self.send_response(404)
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                    return
                start = 0
                rng = self.headers.get("Range")
                if rng and rng.startswith("bytes="):
                    start = int(rng[6:].split("-")[0])
                self._headers(name, len(body) - start, 206 if start else 200)
                if start:
                    self.send_header("Content-Range", f"bytes {start}-{len(body) - 1}/{len(body)}")
                self.end_headers()
                try:
                    for i in range(start, len(body), 65536):
                        self.wfile.write(body[i:i + 65536])
                        if name == "model.safetensors" and hub.delay_s:
                            time.sleep(hub.delay_s)
                except OSError:
                    pass  # il motore e' uscito a meta' (annullamento)

        class Server(http.server.ThreadingHTTPServer):
            daemon_threads = True

        self.server = Server(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def close(self) -> None:
        self.server.shutdown()
        self.server.server_close()


def _fake_catalog(tmp: Path) -> Path:
    path = tmp / "catalogo_prova.json"
    path.write_text(json.dumps({"versione_schema": 1, "aggiornato": "2026-12-01", "modelli": [{
        "chiave": "mini", "nome": "Mini", "caricatore": "transformers_seg", "repo": FAKE_REPO,
        "revisione": FAKE_REV, "risoluzione": 1024, "dimensione_mb": 4, "licenza": "MIT",
        "nel_selettore": True}]}), encoding="utf-8")
    return path


def _hub_env(cache: Path, endpoint: str | None = None) -> dict:
    import os

    env = {k: v for k, v in os.environ.items() if not k.startswith("HF_")}
    env.update(HF_HUB_CACHE=str(cache), HF_HUB_DISABLE_XET="1", HF_HUB_DISABLE_TELEMETRY="1",
               PYTHONPATH=str(HERE.parent) + os.pathsep + env.get("PYTHONPATH", ""))
    if endpoint:
        env["HF_ENDPOINT"] = endpoint
    return env


def run_command(args: list[str], env: dict, send_when=None,
                module: bool = True) -> tuple[list[dict], str, int]:
    """Lancia `python -m removebg <args>` (un comando di gestione) e legge gli eventi; con
    `module=False` gli argomenti sono quelli di `python -P` (per `-c <codice>`).
    Lo stderr va su un file (non su una pipe: se nessuno lo legge, il motore si pianta)."""
    cmd = [sys.executable, "-P", *(["-m", "removebg"] if module else []), *args]
    events: list[dict] = []
    with tempfile.TemporaryFile("w+", encoding="utf-8", errors="replace") as err:
        proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=err,
                                text=True, encoding="ascii", env=env)
        assert proc.stdout is not None and proc.stdin is not None
        sent = False
        for line in proc.stdout:
            ev = json.loads(line)
            events.append(ev)
            if send_when is not None and not sent:
                command = send_when(ev)
                if command is not None:
                    proc.stdin.write(command + "\n")
                    proc.stdin.flush()
                    sent = True
        proc.stdin.close()
        code = proc.wait()
        err.seek(0)
        return events, err.read(), code


def _write_fake_snapshot(cache: Path, files: dict | None = None) -> None:
    snap = cache / f"models--{FAKE_REPO.replace('/', '--')}" / "snapshots" / FAKE_REV
    snap.mkdir(parents=True, exist_ok=True)
    for name, body in (files or FAKE_FILES).items():
        (snap / name).write_bytes(body)


def test_modelli_rimuovi(tmp: Path) -> bool:
    print("Comandi `modelli` e `rimuovi` su una cache finta")
    cache = tmp / "hub"
    cache.mkdir()
    env = _hub_env(cache)
    cat = _fake_catalog(tmp)

    events, _, code = run_command(["modelli", "--catalogo", str(cat)], env)
    ok = check("cache vuota: model non installato, poi done",
               code == 0 and events == [{"event": "model", "key": "mini", "installed": False,
                                         "size_bytes": 0, "revision": FAKE_REV}, {"event": "done"}], str(events))

    partial = {k: v for k, v in FAKE_FILES.items() if k != "birefnet.py"}
    _write_fake_snapshot(cache, partial)
    events, _, _ = run_command(["modelli", "--catalogo", str(cat)], env)
    ok &= check("cartella incompleta (manca un .py del modello): non installato", events[0]["installed"] is False)

    _write_fake_snapshot(cache)
    events, _, _ = run_command(["modelli", "--catalogo", str(cat)], env)
    size = sum(len(FAKE_FILES[n]) for n in FAKE_FILES)
    ok &= check("cartella completa: installato, con la dimensione",
                events[0]["installed"] is True and events[0]["size_bytes"] == size, str(events[0]))

    events, _, code = run_command(["rimuovi", "mini", "--catalogo", str(cat)], env)
    ok &= check("rimuovi: removed con i byte liberati e done",
                code == 0 and events[0]["event"] == "removed" and events[0]["key"] == "mini"
                and events[0]["freed_bytes"] > 0 and events[-1] == {"event": "done"}, str(events))
    events, _, _ = run_command(["modelli", "--catalogo", str(cat)], env)
    ok &= check("dopo rimuovi non e' piu' installato", events[0]["installed"] is False)
    ok &= check("la cache e' tornata vuota", not any(cache.iterdir()), str(list(cache.iterdir())))
    events, _, code = run_command(["rimuovi", "mini", "--catalogo", str(cat)], env)
    ok &= check("rimuovi di un modello non scaricato: nessun errore, 0 byte",
                code == 0 and events[0]["freed_bytes"] == 0, str(events))
    events, _, code = run_command(["rimuovi", "inesistente", "--catalogo", str(cat)], env)
    ok &= check("chiave fuori catalogo: fatal in italiano, uscita 2",
                code == 2 and events == [{"event": "fatal", "message": "Il modello inesistente non è nel catalogo."}],
                str(events))
    events, _, code = run_command(["modelli", "--catalogo", str(tmp / "manca.json")], env)
    ok &= check("catalogo illeggibile: fatal, uscita 2",
                code == 2 and events[0]["event"] == "fatal" and "catalogo" in events[0]["message"], str(events))
    return ok


def test_scarica(tmp: Path) -> bool:
    print("Comando `scarica` contro un finto Hub: eventi, solo i file necessari, gia' scaricato")
    cache = tmp / "hub"
    cache.mkdir()
    cat = _fake_catalog(tmp)
    hub = FakeHub(delay_s=0.04)
    try:
        env = _hub_env(cache, hub.url)
        events, err, code = run_command(["scarica", "mini", "--catalogo", str(cat)], env)
    finally:
        hub.close()
    kinds = _kinds(events)
    total = sum(len(FAKE_FILES[n]) for n in FAKE_FILES if n != "README.md")
    ok = check("uscita 0, download_start prima, download_done ultimo",
               code == 0 and kinds[0] == "download_start" and kinds[-1] == "download_done"
               and set(kinds[1:-1]) == {"download_progress"}, f"{code} {kinds}\n{err[-800:]}")
    ok &= check("total_bytes = solo i file che servono (niente README)",
                events[0] == {"event": "download_start", "key": "mini", "total_bytes": total}, str(events[0]))
    prog = [e["done_bytes"] for e in events if e["event"] == "download_progress"]
    ok &= check("progressi crescenti, mai oltre il totale, l'ultimo e' il totale",
                prog == sorted(prog) and max(prog) <= total and prog[-1] == total and len(prog) >= 3, str(prog))
    ok &= check("download_done con la dimensione sul disco",
                events[-1]["size_bytes"] == total and events[-1]["key"] == "mini", str(events[-1]))
    ok &= check("download_done: already_present false (scaricato davvero)",
                events[-1].get("already_present") is False, str(events[-1]))
    ok &= check("README non scaricato", not any("README" in r for r in hub.requests if r.startswith("GET /prova")))
    events, _, _ = run_command(["modelli", "--catalogo", str(cat)], env)
    ok &= check("`modelli` lo vede installato", events[0]["installed"] is True and events[0]["size_bytes"] == total)

    # Gia' scaricato: nessuna rete (il server e' chiuso), stessi eventi, subito.
    events, _, code = run_command(["scarica", "mini", "--catalogo", str(cat)], env)
    ok &= check("gia' scaricato: start, progress, done senza rete",
                code == 0 and _kinds(events) == ["download_start", "download_progress", "download_done"],
                str(events))
    ok &= check("gia' scaricato: already_present true (niente da annotare nel registro dell'app)",
                bool(events) and events[-1].get("already_present") is True, str(events[-1:]))
    return ok


def test_scarica_annulla(tmp: Path) -> bool:
    print("`scarica` annullato a meta' con `cancel`, poi ripreso")
    cache = tmp / "hub"
    cache.mkdir()
    cat = _fake_catalog(tmp)
    hub = FakeHub(delay_s=0.15)
    try:
        env = _hub_env(cache, hub.url)
        events, err, code = run_command(
            ["scarica", "mini", "--catalogo", str(cat)], env,
            send_when=lambda ev: "cancel" if ev["event"] == "download_progress" and ev["done_bytes"] > 0 else None)
        kinds = _kinds(events)
        ok = check("download_cancelled, uscita 1, niente download_done",
                   code == 1 and kinds[-1] == "download_cancelled" and "download_done" not in kinds,
                   f"{code} {kinds}\n{err[-800:]}")
        mevents, _, _ = run_command(["modelli", "--catalogo", str(cat)], env)
        ok &= check("a meta' il modello non risulta scaricato", mevents[0]["installed"] is False)

        hub.delay_s = 0.0
        events, err, code = run_command(["scarica", "mini", "--catalogo", str(cat)], env)
        ok &= check("riscarico completo dopo l'annullamento",
                    code == 0 and events[-1]["event"] == "download_done", f"{code} {_kinds(events)}\n{err[-800:]}")
    finally:
        hub.close()
    mevents, _, _ = run_command(["modelli", "--catalogo", str(cat)], env)
    ok &= check("ora e' installato", mevents[0]["installed"] is True)
    revents, _, _ = run_command(["rimuovi", "mini", "--catalogo", str(cat)], env)
    ok &= check("e si rimuove", revents[0]["event"] == "removed"
                and not any(p.name.startswith("models--") for p in cache.iterdir()))
    return ok


def test_scarica_errori(tmp: Path) -> bool:
    print("`scarica` senza rete: fatal in italiano, nessun gergo")
    cache = tmp / "hub"
    cache.mkdir()
    cat = _fake_catalog(tmp)
    hub = FakeHub()
    url = hub.url
    hub.close()  # nessuno ascolta piu' su quella porta
    events, err, code = run_command(["scarica", "mini", "--catalogo", str(cat)], _hub_env(cache, url))
    ok = check("fatal di rete, uscita 2", code == 2 and events[-1] == {
        "event": "fatal", "message": "Impossibile scaricare il modello. "
        "Controlla la connessione a Internet e riprova."}, f"{code} {events}\n{err[-600:]}")
    ok &= check("dettaglio tecnico su stderr", "Traceback" in err or "Error" in err)
    return ok


def _py_files() -> list[Path]:
    root = HERE.parent
    skip = {".venv", "__pycache__", "dist", "app", ".git", ".claude", "node_modules"}
    # build\out\ (Fase 5) contiene il runtime con le librerie di terzi: non e' codice del repository.
    # removebg\terzi\ e' codice di terzi copiato com'e': le sue funzioni di download che il motore
    # non chiama (from_origin di nobg) restano; quelle che usa sono controllate in test_revisioni_fissate.
    return [p for p in root.rglob("*.py") if not skip & set(p.relative_to(root).parts)
            and p.relative_to(root).parts[:2] not in (("build", "out"), ("removebg", "terzi"))]


def test_revisioni_fissate(tmp: Path) -> bool:
    print("Ogni caricamento HuggingFace del repository (removebg/ e bakeoff/) ha revision=")
    import ast

    names = {"from_pretrained", "hf_hub_download", "snapshot_download"}
    offenders: list[str] = []
    count = 0
    for path in _py_files():
        try:
            tree = ast.parse(path.read_text(encoding="utf-8-sig"))
        except SyntaxError:
            continue
        for node in ast.walk(tree):
            if not isinstance(node, ast.Call):
                continue
            f = node.func
            name = f.attr if isinstance(f, ast.Attribute) else getattr(f, "id", "")
            if name in names:
                count += 1
                if not any(k.arg == "revision" for k in node.keywords):
                    offenders.append(f"{path.relative_to(HERE.parent)}:{node.lineno} {name}")
    ok = check("trovati dei caricamenti (il test non e' vuoto)", count >= 8, str(count))
    ok &= check("nessuno senza revision=", not offenders, "; ".join(offenders))

    # removebg\terzi\ (escluso sopra): withoutBG scarica con il suo _hf_download(**kwargs), che
    # riceve revision=self._hf_revision, fissata in HF_REVISION (= catalogo, test_catalogo).
    wbg = (HERE.parent / "removebg" / "terzi" / "withoutbg" / "models.py").read_text(encoding="utf-8")
    ok &= check("withoutbg: i download passano revision=self._hf_revision fissata",
                "revision=self._hf_revision" in wbg and "self._hf_revision: str | None = HF_REVISION" in wbg)
    return ok


def test_catalogo_percorsi(tmp: Path) -> bool:
    print("Catalogo: chiavi e repository con percorsi ostili scartati, radici dei percorsi protette")
    from removebg import catalogo, registry

    base = {"nome": "A", "caricatore": "transformers_seg", "repo": "x/a",
            "revisione": "0" * 40, "risoluzione": 1024}
    bad = [
        {**base, "chiave": "../k"}, {**base, "chiave": "a\\..\\b"}, {**base, "chiave": "A"},
        {**base, "chiave": "k", "repo": "x\\..\\.."}, {**base, "chiave": "k", "repo": "../k"},
        {**base, "chiave": "k", "repo": "x/.."}, {**base, "chiave": "k", "repo": "a/b/c"},
        {**base, "chiave": "k", "repo": "senza_barra"}, {**base, "chiave": "k", "repo": "x/a:b"},
        {**base, "chiave": "k", "caricatore": "inspyrenet"},
    ]
    good = {**base, "chiave": "buona", "repo": "Owner-1/Nome_2.x"}
    path = tmp / "c.json"
    path.write_text(json.dumps({"versione_schema": 1, "modelli": bad + [good]}), encoding="utf-8")
    entries = catalogo.load_catalog(path)
    ok = check("restano solo le voci con nomi innocui", [e.key for e in entries] == ["buona"], str([e.key for e in entries]))

    path.write_text('{"versione_schema": 1, "modelli": [{"chiave": "k", "nome": "K", '
                    '"caricatore": "ben2", "repo": "x/k", "revisione": "' + "1" * 40 + '", '
                    '"risoluzione": 8, "dimensione_mb": Infinity}]}', encoding="utf-8")
    e = catalogo.load_catalog(path)[0]
    ok &= check("dimensione_mb non finita diventa 0", e.size_mb == 0, str(e.size_mb))

    import os

    old = os.environ.get("HF_HUB_CACHE"), os.environ.get(registry.ONNX_DIR_ENV)
    os.environ["HF_HUB_CACHE"] = str(tmp / "cache")
    os.environ[registry.ONNX_DIR_ENV] = str(tmp / "onnx")
    try:
        for repo in ("x\\..\\..", "x/..", "../x", "a/b/c"):
            try:
                catalogo.repo_dir(repo)
                refused = False
            except ValueError:
                refused = True
            ok &= check(f"repo_dir rifiuta {repo!r}", refused)
        for key in ("..\\x", "../x", "a/b", ""):
            try:
                registry.onnx_model_path(key)
                refused = False
            except ValueError:
                refused = True
            ok &= check(f"onnx_model_path rifiuta {key!r}", refused)
        ok &= check("repo_dir buono resta dentro la cache",
                    catalogo.repo_dir("x/a").parent == tmp / "cache")
        ok &= check("onnx_model_path buono", registry.onnx_model_path("birefnet_lite").parent == tmp / "onnx")
    finally:
        for var, val in zip(("HF_HUB_CACHE", registry.ONNX_DIR_ENV), old):
            if val is None:
                os.environ.pop(var, None)
            else:
                os.environ[var] = val
    return ok


def test_catalogo_incluso_rotto(tmp: Path) -> bool:
    print("Catalogo incluso rotto: import senza errori, --catalogo valido funziona, altrimenti fatal/2")
    import os

    import removebg

    pkg = tmp / "pkg" / "removebg"
    shutil.copytree(Path(removebg.__file__).parent, pkg, ignore=shutil.ignore_patterns("__pycache__"))
    (pkg / "catalogo.json").write_text("{rotto", encoding="utf-8")
    good = _fake_catalog(tmp)
    env = _hub_env(tmp / "hub")
    env["PYTHONPATH"] = str(tmp / "pkg")
    ok = True

    events, err, code = run_command(["modelli", "--catalogo", str(good)], env)
    ok &= check("modelli con --catalogo valido: funziona", code == 0 and events[0]["key"] == "mini", f"{code} {events}")
    events, _, code = run_command(["modelli"], env)
    ok &= check("modelli senza --catalogo: fatal, uscita 2",
                code == 2 and events == [{"event": "fatal", "message": "Il catalogo dei modelli non si può leggere."}],
                str(events))
    events, _, code = run_command(["scarica", "mini"], env)
    ok &= check("scarica senza --catalogo: fatal, uscita 2", code == 2 and events[-1]["event"] == "fatal", str(events))
    photo = tmp / "a.png"
    cmd = [sys.executable, "-P", "-m", "removebg", "--preset", "veloce", str(photo)]
    proc = subprocess.run(cmd, capture_output=True, text=True, encoding="ascii", env=env, input="")
    evs = [json.loads(l) for l in proc.stdout.splitlines()]
    ok &= check("elaborazione senza --catalogo: fatal, uscita 2, nessun traceback sullo stdout",
                proc.returncode == 2 and evs and evs[-1]["event"] == "fatal", f"{proc.returncode} {evs}")
    r = subprocess.run([sys.executable, "-P", "-c", "import removebg.registry"], env=env,
                       capture_output=True, text=True)
    ok &= check("import removebg.registry non legge il catalogo", r.returncode == 0, r.stderr[-300:])
    return ok


def test_gestione_guasti(tmp: Path) -> bool:
    print("Guasti dei comandi: fatal in italiano e uscita 2; rimuovi non dice removed se non cancella")
    cache = tmp / "hub"
    cache.mkdir()
    env = _hub_env(cache)
    cat = _fake_catalog(tmp)
    ok = True

    boom = ("import sys\nfrom removebg import catalogo\n"
            "def boom(*a, **k):\n    raise RuntimeError('guasto di prova')\n"
            "catalogo.is_installed = boom\n"
            f"sys.argv = ['x', 'modelli', '--catalogo', {str(cat)!r}]\n"
            "from removebg.__main__ import main\nsys.exit(main())\n")
    events, err, code = run_command(["-c", boom], env, module=False)
    ok &= check("modelli con un guasto: fatal in italiano, uscita 2, traceback su stderr",
                code == 2 and events == [{"event": "fatal", "message":
                    "Impossibile leggere l'elenco dei modelli. Dettagli nel log."}] and "guasto di prova" in err,
                f"{code} {events}")

    _write_fake_snapshot(cache)
    nodel = ("import shutil, sys\n"
             "def nodel(*a, **k):\n    raise PermissionError(13, 'file aperto in un altro programma')\n"
             "shutil.rmtree = nodel\n"
             f"sys.argv = ['x', 'rimuovi', 'mini', '--catalogo', {str(cat)!r}]\n"
             "from removebg.__main__ import main\nsys.exit(main())\n")
    events, err, code = run_command(["-c", nodel], env, module=False)
    ok &= check("rimuovi che non riesce a cancellare: fatal in italiano, uscita 2, mai removed",
                code == 2 and [e["event"] for e in events] == ["fatal"]
                and "rimuovere" in events[0]["message"] and "PermissionError" in err, f"{code} {events}")
    still = (cache / f"models--{FAKE_REPO.replace('/', '--')}" / "snapshots" / FAKE_REV / "birefnet.py").exists()
    ok &= check("il modello e' ancora li'", still)

    # Altre revisioni dello stesso repository: restano.
    _write_fake_snapshot(cache)
    other = cache / f"models--{FAKE_REPO.replace('/', '--')}" / "snapshots" / ("cd" * 20)
    other.mkdir()
    (other / "config.json").write_bytes(b"{}")
    events, _, code = run_command(["rimuovi", "mini", "--catalogo", str(cat)], env)
    snaps = sorted(p.name for p in (cache / f"models--{FAKE_REPO.replace('/', '--')}" / "snapshots").iterdir())
    ok &= check("rimuovi toglie solo la revisione del catalogo, l'altra resta",
                code == 0 and snaps == ["cd" * 20], f"{code} {snaps} {events}")

    # Un repository che scan_cache_dir scarta con un warning (in snapshots/ un file invece di
    # una cartella): la snapshot si toglie a mano; se nemmeno cosi' se ne va, fatal e mai removed.
    _write_fake_snapshot(cache)
    (cache / f"models--{FAKE_REPO.replace('/', '--')}" / "snapshots" / "rotto").write_bytes(b"x")
    events, err, code = run_command(["-c", nodel], env, module=False)
    ok &= check("repository scartato e snapshot che non si cancella: fatal, uscita 2, mai removed",
                code == 2 and [e["event"] for e in events] == ["fatal"], f"{code} {events}")
    still = (cache / f"models--{FAKE_REPO.replace('/', '--')}" / "snapshots" / FAKE_REV / "birefnet.py").exists()
    ok &= check("il modello e' ancora li'", still)
    events, err, code = run_command(["rimuovi", "mini", "--catalogo", str(cat)], env)
    ok &= check("repository scartato dalla scansione: la snapshot si toglie lo stesso, removed",
                code == 0 and [e["event"] for e in events] == ["removed", "done"], f"{code} {events}")
    gone = not (cache / f"models--{FAKE_REPO.replace('/', '--')}" / "snapshots" / FAKE_REV).exists()
    ok &= check("la snapshot non c'e' piu'", gone)
    return ok


def test_fatal_imprevisto(tmp: Path) -> bool:
    print("Guasto non previsto prima del lotto (fuori da ogni try): fatal e uscita 2, non 1")
    cache = tmp / "hub"
    cache.mkdir()
    env = _hub_env(cache)
    boom = ("import sys\nfrom removebg import registry\n"
            "def boom(*a, **k):\n    raise RuntimeError('guasto di prova')\n"
            "registry.pick_backend = boom\n"
            f"sys.argv = ['x', '--preset', 'veloce', '--device', 'cpu', '--backend', 'auto', {str(tmp / 'foto.jpg')!r}]\n"
            "from removebg.__main__ import main\nsys.exit(main())\n")
    events, err, code = run_command(["-c", boom], env, module=False)
    ok = check("fatal per l'utente, uscita 2, traceback su stderr",
               code == 2 and events == [{"event": "fatal", "message":
                   "Impossibile preparare la qualità Bassa. Dettagli nel log."}] and "guasto di prova" in err,
               f"{code} {events}")
    print("Guasto non previsto dopo model_ready (fuori dal try dei file): fatal generico, non 'preparare'")
    late = ("import sys\nfrom removebg import registry\n"
            "class Finto:\n    dtype = 'fp32'\n"
            "    def predict(self, *a, **k):\n        raise AssertionError('non si arriva qui')\n"
            "    def unload(self):\n        raise RuntimeError('guasto tardivo di prova')\n"
            "registry.load = lambda *a, **k: Finto()\n"
            f"sys.argv = ['x', '--preset', 'veloce', '--device', 'cpu', '--backend', 'torch', {str(tmp / 'manca.jpg')!r}]\n"
            "from removebg.__main__ import main\nsys.exit(main())\n")
    events, err, code = run_command(["-c", late], env, module=False)
    kinds = [e["event"] for e in events]
    ok &= check("dopo model_ready: messaggio generico, uscita 2, traceback su stderr",
                code == 2 and "model_ready" in kinds and events[-1] == {"event": "fatal", "message":
                    "Elaborazione interrotta da un errore imprevisto. Dettagli nel log."}
                and "guasto tardivo di prova" in err,
                f"{code} {kinds} {events[-1:]}")
    return ok


def _withoutbg_bundle(tmp: Path) -> Path:
    """Un pacchetto withoutbg finto (schema 3, routed) con quattro "reti" di pochi byte e i loro
    SHA-256 nel .onnx.json. Restituisce il percorso del .onnx (per WITHOUTBG_MODEL_PATH)."""
    import hashlib

    files = {"router": "backbone.onnx", "coarse": "withoutbg-open-weights.onnx",
             "birefnet": "birefnet.onnx", "stroke_edit": "stroke.onnx"}
    sidecar: dict = {"schema_version": 3, "pipeline": "routed", "max_inference_size": [64, 64]}
    small = {"size": 8, "interpolation": "bilinear", "antialias": False}
    for name, filename in files.items():
        data = f"rete finta {name}".encode()
        (tmp / filename).write_bytes(data)
        sidecar[name] = {"file": filename, "sha256": hashlib.sha256(data).hexdigest()}
    sidecar["router"].update(inputs={"rgb_matting": small}, logits_name="logits", feature_names=["f0"],
                             categories=["fine_strand", "hard_opaque"], birefnet_categories=["hard_opaque"])
    sidecar["coarse"].update(inputs={"rgb_matting": small}, feature_names=["f0"], output_name="alpha",
                             edit_depth_name="edit_depth")
    sidecar["birefnet"].update(inputs={"rgb": small}, output_name="alpha")
    sidecar["stroke_edit"].update(input_name="x", output_name="y")
    model = tmp / files["coarse"]
    model.with_suffix(".onnx.json").write_text(json.dumps(sidecar), encoding="utf-8")
    return model


def test_withoutbg_pigro(tmp: Path) -> bool:
    """withoutbg apre al caricamento solo router e coarse (con lo SHA-256), BiRefNet alla prima
    foto che il router gli manda, stroke_edit mai. File mancanti o rotti: ModelUnavailable al
    caricamento, oppure (BiRefNet rotto) un messaggio chiaro sulla foto. onnxruntime e' finto:
    niente pesi veri."""
    print("withoutbg: caricamento pigro delle reti, integrita' sulle reti usate")
    import os

    import onnxruntime

    from removebg import pipeline, registry

    opened: list[str] = []
    route = {"category": 0}

    class FakeSession:
        def __init__(self, path, providers=None):
            self.name = Path(path).name
            opened.append(self.name)

        def get_providers(self):
            return ["CPUExecutionProvider"]

        def run(self, names, feeds):
            if self.name == "backbone.onnx":
                logits = np.zeros((1, 2), np.float32)
                logits[0, route["category"]] = 1.0
                return [logits, np.zeros((1, 1), np.float32)]
            value = 0.25 if self.name == "birefnet.onnx" else 0.75
            return [np.full((1, 1, 8, 8), value, np.float32)]

    model_path = _withoutbg_bundle(tmp)
    real_session = onnxruntime.InferenceSession
    old_env = os.environ.get("WITHOUTBG_MODEL_PATH")
    onnxruntime.InferenceSession = FakeSession
    os.environ["WITHOUTBG_MODEL_PATH"] = str(model_path)
    image = np.full((16, 16, 3), 0.5, np.float32)

    def load_error() -> str:
        try:
            registry.load("withoutbg", device="cpu", half=False).unload()
            return "nessun errore"
        except registry.ModelUnavailable as exc:
            return f"ModelUnavailable: {exc}"

    try:
        loaded = registry.load("withoutbg", device="cpu", half=False)
        ok = check("caricamento: solo router e coarse", sorted(opened) == ["backbone.onnx", "withoutbg-open-weights.onnx"],
                   str(opened))
        alpha, _ = loaded.predict(image)
        ok &= check("foto per il matting: BiRefNet non si apre", "birefnet.onnx" not in opened
                    and abs(float(alpha.mean()) - 0.75) < 0.01, f"{opened} {alpha.mean():.3f}")
        route["category"] = 1
        alpha, _ = loaded.predict(image)
        ok &= check("foto per BiRefNet: si apre alla prima", opened.count("birefnet.onnx") == 1
                    and abs(float(alpha.mean()) - 0.25) < 0.01, f"{opened} {alpha.mean():.3f}")
        loaded.predict(image)
        ok &= check("BiRefNet aperto una volta sola, stroke_edit mai",
                    opened.count("birefnet.onnx") == 1 and "stroke.onnx" not in opened, str(opened))
        loaded.unload()

        # BiRefNet rotto: il caricamento passa (non lo si legge), la foto che lo usa no.
        (tmp / "birefnet.onnx").write_bytes(b"rete rotta")
        opened.clear()
        loaded = registry.load("withoutbg", device="cpu", half=False)
        try:
            loaded.predict(image)
            message = "nessun errore"
        except pipeline.UserError as exc:
            message = str(exc)
        ok &= check("BiRefNet rotto: messaggio chiaro alla foto", message ==
                    "I file del modello sono danneggiati. Rimuovi il modello e scaricalo di nuovo.", message)
        ok &= check("BiRefNet rotto: non aperto", "birefnet.onnx" not in opened, str(opened))
        loaded.unload()

        (tmp / "birefnet.onnx").unlink()
        got = load_error()
        ok &= check("BiRefNet mancante: ModelUnavailable al caricamento",
                    got.startswith("ModelUnavailable") and "birefnet.onnx" in got, got)
        (tmp / "birefnet.onnx").write_bytes(b"rete finta birefnet")
        (tmp / "backbone.onnx").write_bytes(b"rete rotta")
        got = load_error()
        ok &= check("router rotto: ModelUnavailable al caricamento (SHA-256)",
                    got.startswith("ModelUnavailable") and "checksum mismatch: router" in got, got)
    finally:
        onnxruntime.InferenceSession = real_session
        if old_env is None:
            os.environ.pop("WITHOUTBG_MODEL_PATH", None)
        else:
            os.environ["WITHOUTBG_MODEL_PATH"] = old_env
    return bool(ok)


def test_scrittura(tmp: Path) -> bool:
    print("Pipeline con un modello finto: foto gia' trasparente, errori di scrittura")
    import errno
    import os
    import stat

    from PIL import Image

    from removebg import pipeline, refine
    from removebg.presets import PRESETS

    class Fake:
        def predict(self, image):
            return np.ones(image.shape[:2], np.float32), None

    rgba = np.zeros((24, 32, 4), np.uint8)
    rgba[..., 1] = 200
    rgba[:, 16:, 3] = 255
    src = tmp / "trasparente.png"
    Image.fromarray(rgba, "RGBA").save(src)
    out = pipeline.output_path(src)

    def run() -> str:
        try:
            pipeline.process_file(src, Fake(), PRESETS["veloce"], lambda *a, **k: None, lambda: False)
            return ""
        except pipeline.UserError as exc:
            return str(exc)

    msg = run()
    arr = cv2.imread(str(out), cv2.IMREAD_UNCHANGED)
    ok = check("alpha finale = alpha del modello x alpha originale",
               arr is not None and arr[:, :16, 3].max() == 0 and arr[:, 16:, 3].min() == 65535, msg)

    os.chmod(out, stat.S_IREAD)
    try:
        msg = run()
    finally:
        os.chmod(out, stat.S_IREAD | stat.S_IWRITE)
    ok &= check("cutout esistente di sola lettura: messaggio suo",
                msg == "Impossibile sostituire trasparente_cutout.png: il file è di sola lettura.", msg)

    def fails_with(code):
        def fake_open(path, *a, **k):
            raise OSError(code, os.strerror(code), path)
        return fake_open

    for code, expected in ((errno.EACCES, "Impossibile scrivere nella cartella."),
                           (errno.ENOSPC, "Spazio su disco esaurito.")):
        refine.open = fails_with(code)  # il .tmp non si apre: cartella protetta, disco pieno
        try:
            msg = run()
        finally:
            del refine.open
        ok &= check(f"il .tmp non si apre ({errno.errorcode[code]}): UserError breve", msg == expected, msg)
    ok &= check("nessun .tmp rimasto", not list(tmp.glob("*.tmp")), str(list(tmp.glob("*.tmp"))))
    return bool(ok)


def test_stesso_output(tmp: Path) -> bool:
    print("foto.jpg e foto.png nello stesso lotto: il secondo fallisce, non sovrascrive")
    jpg = tmp / "foto.jpg"
    _make_small_jpeg(jpg, long_side=480)
    png = tmp / "foto.png"
    shutil.copy(SYNTH_PHOTO, png)
    events, bad, code = run_engine([jpg, png], "veloce", tmp / "stesso.log")
    terminal = {e["index"]: e for e in events if e["event"] in ("file_done", "file_error", "file_cancelled")}
    ok = check("stdout solo JSON", not bad, str(bad[:2]))
    ok &= check("il primo riesce, il secondo fallisce",
                {i: e["event"] for i, e in terminal.items()} == {0: "file_done", 1: "file_error"}, str(terminal))
    message = terminal.get(1, {}).get("message", "")
    ok &= check("messaggio breve", message == "Stesso file d'uscita di foto.jpg.", message)
    from PIL import Image

    with Image.open(tmp / "foto_cutout.png") as im, Image.open(jpg) as first, Image.open(png) as second:
        sizes = (im.size, first.size, second.size)
    ok &= check("il cutout e' quello della prima foto", sizes[0] == sizes[1] != sizes[2], str(sizes))
    ok &= check("uscita 1", code == 1, str(code))
    return bool(ok)


def test_scarica_spazio(tmp: Path) -> bool:
    print("Controllo dello spazio: conta solo i byte che mancano")
    cache = tmp / "hub"
    cache.mkdir()
    cat = _fake_catalog(tmp)
    hub = FakeHub()
    try:
        env = _hub_env(cache, hub.url)

        def script(free: int) -> str:
            return ("import sys\nfrom removebg import gestione\n"
                    f"gestione._free_space = lambda p: {free}\n"
                    f"sys.argv = ['x', 'scarica', 'mini', '--catalogo', {str(cat)!r}]\n"
                    "from removebg.__main__ import main\nsys.exit(main())\n")

        total = sum(len(FAKE_FILES[n]) for n in FAKE_FILES if n != "README.md")
        events, _, code = run_command(["-c", script(total // 2)], env, module=False)
        ok = check("poco spazio e niente scaricato: fatal con il messaggio del disco, uscita 2",
                   code == 2 and events[-1] == {"event": "fatal", "message":
                       "Spazio su disco insufficiente per scaricare questo modello. Libera dello spazio e riprova."},
                   str(events[-1]))
        # Tre quarti gia' nei `.incomplete`: bastano 1,1 volte il quarto che manca.
        blobs = cache / f"models--{FAKE_REPO.replace('/', '--')}" / "blobs"
        blobs.mkdir(parents=True, exist_ok=True)
        (blobs / "abc.incomplete").write_bytes(b"x" * (total * 3 // 4))
        events, err, code = run_command(["-c", script(total // 2)], env, module=False)
        ok &= check("con i tre quarti gia' presenti lo spazio basta", code == 0
                    and events[-1]["event"] == "download_done", f"{code} {events[-1]}\n{err[-400:]}")
    finally:
        hub.close()
    return ok


def test_scarica_revisione(tmp: Path) -> bool:
    print("Il finto Hub rifiuta ogni revisione diversa da quella del catalogo; ripresa vera")
    cache = tmp / "hub"
    cache.mkdir()
    cat = _fake_catalog(tmp)
    wrong = tmp / "catalogo_altra.json"
    data = json.loads(cat.read_text(encoding="utf-8"))
    data["modelli"][0]["revisione"] = "cd" * 20
    wrong.write_text(json.dumps(data), encoding="utf-8")
    hub = FakeHub(delay_s=0.1)
    try:
        env = _hub_env(cache, hub.url)
        events, _, code = run_command(["scarica", "mini", "--catalogo", str(wrong)], env)
        ok = check("una revisione che l'Hub non ha: fatal, uscita 2", code == 2 and events[-1]["event"] == "fatal", str(events[-1]))
        ok &= check("tutte le richieste portavano la revisione del catalogo (mai main)",
                    all(("cd" * 20) in r for r in hub.requests if "/api/" in r or "/resolve/" in r), str(hub.requests[:4]))

        hub.requests.clear()
        events, _, code = run_command(
            ["scarica", "mini", "--catalogo", str(cat)], env,
            send_when=lambda ev: "cancel" if ev["event"] == "download_progress" and ev["done_bytes"] > 300_000 else None)
        ok &= check("annullato a meta'", code == 1 and events[-1]["event"] == "download_cancelled", str(events[-1]))
        partial = sum(p.stat().st_size for p in cache.rglob("*.incomplete"))
        ok &= check("restano dei byte parziali", partial > 0, str(partial))
        hub.requests.clear()
        hub.delay_s = 0.0
        events, _, code = run_command(["scarica", "mini", "--catalogo", str(cat)], env)
        ranges = [r for r in hub.requests if "model.safetensors" in r and "Range" in r]
        ok &= check("il riscarico riparte dai byte gia' scaricati (Range > 0)",
                    code == 0 and any(not r.endswith("bytes=0-") for r in ranges), str(ranges))
        ok &= check("tutte le richieste con la revisione giusta", all(
            FAKE_REV in r for r in hub.requests if "/api/" in r or "/resolve/" in r), str(hub.requests))
    finally:
        hub.close()
    return ok


def test_forza_gpu(tmp: Path) -> bool:
    """--forza-gpu (Fase 5): salta solo la soglia di 6 GB di pick_device. Logica provata con
    proprieta' finte, quindi anche su una macchina senza GPU; poi il motore vero accetta l'opzione."""
    print("--forza-gpu: soglia dei 6 GB saltata solo se richiesto")
    from types import SimpleNamespace

    from removebg import registry

    gb = 1024**3
    p620 = SimpleNamespace(name="Quadro P620", total_memory=2 * gb, major=6, minor=1)
    small_tc = SimpleNamespace(name="RTX 3050 4GB", total_memory=4 * gb, major=8, minor=6)
    big = SimpleNamespace(name="RTX 4070", total_memory=12 * gb, major=8, minor=9)
    old_big = SimpleNamespace(name="GTX 1080", total_memory=8 * gb, major=6, minor=1)

    d = registry.decide_device
    ok = check("piccola senza forzatura: CPU", d(True, p620)[:2] == ("cpu", False), d(True, p620)[2])
    forced = d(True, p620, force_gpu=True)
    ok &= check("piccola forzata: CUDA fp32 (senza tensor core)", forced[:2] == ("cuda", False), forced[2])
    ok &= check("motivo della forzatura nel testo", "--forza-gpu" in forced[2], forced[2])
    ok &= check("piccola con tensor core forzata: CUDA fp16", d(True, small_tc, force_gpu=True)[:2] == ("cuda", True))
    ok &= check("grande: CUDA fp16, forzata o no",
                d(True, big)[:2] == ("cuda", True) and d(True, big, force_gpu=True)[:2] == ("cuda", True))
    ok &= check("grande senza tensor core: CUDA fp32", d(True, old_big)[:2] == ("cuda", False))
    ok &= check("senza CUDA la forzatura non inventa una GPU", d(False, None, force_gpu=True)[:2] == ("cpu", False))

    # Il motore vero: annullato appena emette start, niente inferenza.
    photo = tmp / "a.png"
    shutil.copy(SYNTH_PHOTO, photo)
    at_start = lambda e: e["event"] == "start"  # noqa: E731
    events, bad, _ = run_engine([photo], "veloce", tmp / "cpu.log", device="cpu", cancel_when=at_start,
                                extra=["--forza-gpu"])
    start = next((e for e in events if e["event"] == "start"), {})
    ok &= check("stdout solo JSON", not bad, str(bad[:2]))
    ok &= check("--device cpu --forza-gpu: vince la CPU", start.get("device") == "cpu", str(start.get("device_reason")))

    expected = registry.pick_device(force_gpu=True)
    for device in ("auto", "cuda"):
        events, bad, code = run_engine([photo], "veloce", tmp / f"{device}.log", device=device, cancel_when=at_start,
                                       extra=["--forza-gpu"])
        start = next((e for e in events if e["event"] == "start"), {})
        ok &= check(f"--device {device} --forza-gpu: scelta = pick_device(force_gpu=True)",
                    start.get("device") == expected[0] and start.get("device_reason") == expected[2],
                    f"uscita {code}, {start.get('device')}: {start.get('device_reason')}")
    return bool(ok)


def test_device_vero(tmp: Path) -> bool:
    """withoutbg gira solo su CPU (onnxruntime solo CPU): anche chiedendo CUDA, `start` e il modello
    caricato riportano `cpu`. Senza GPU: la scelta e' di registry.effective_device, il caricatore e'
    finto e il motore vero si annulla appena emette start, prima di caricare il modello."""
    print("Dispositivo vero: withoutbg solo CPU")
    from removebg import registry

    eff = registry.effective_device
    got = eff("withoutbg", "cuda", True, "auto")
    ok = check("withoutbg chiesto su CUDA fp16: CPU fp32", got[:2] == ("cpu", False), str(got[2]))
    ok &= check("withoutbg su CPU: invariato, nessun motivo", eff("withoutbg", "cpu", False) == ("cpu", False, None))
    ok &= check("birefnet_lite su CUDA: invariato", eff(MODEL, "cuda", True) == ("cuda", True, None))
    ok &= check("backend onnx: invariato", eff("withoutbg", "cuda", True, "onnx") == ("cuda", True, None))

    calls: list[tuple[str, bool]] = []

    def fake(spec, device, half):
        calls.append((device, half))
        return lambda image, res, fit: image[..., 0]

    fake.only_device = "cpu"  # type: ignore[attr-defined]
    real = registry.BUILDERS["withoutbg"]
    registry.BUILDERS["withoutbg"] = fake
    try:
        loaded = registry.load("withoutbg", device="cuda", half=True)
    finally:
        registry.BUILDERS["withoutbg"] = real
    ok &= check("load: il caricatore riceve cpu fp32", calls == [("cpu", False)], str(calls))
    ok &= check("load: LoadedModel riporta cpu fp32", (loaded.device, loaded.dtype) == ("cpu", "fp32"),
                f"{loaded.device} {loaded.dtype}")

    photo = tmp / "a.png"
    shutil.copy(SYNTH_PHOTO, photo)
    at_start = lambda e: e["event"] == "start"  # noqa: E731
    events, bad, code = run_engine([photo], "veloce", tmp / "wbg.log", device="cuda", cancel_when=at_start,
                                   extra=["--model", "withoutbg"])
    start = next((e for e in events if e["event"] == "start"), {})
    ok &= check("stdout solo JSON", not bad, str(bad[:2]))
    ok &= check("motore, withoutbg con --device cuda: start dice cpu",
                start.get("model") == "withoutbg" and start.get("device") == "cpu",
                f"uscita {code}, {start.get('device')}: {start.get('device_reason')}; "
                f"{start.get('backend')}: {start.get('backend_reason')}")
    return bool(ok)


def test_tmp_rimasti(tmp: Path) -> bool:
    print("Inizio lotto: via i .tmp rimasti dei soli file del lotto")
    from removebg import pipeline

    foto = tmp / "foto.jpg"
    altra = tmp / "sub" / "altra.png"
    altra.parent.mkdir()
    mine = [tmp / "foto_cutout.png.tmp", tmp / "sub" / "altra_cutout.png.tmp"]
    foreign = [tmp / "estranea_cutout.png.tmp", tmp / "foto_cutout.png.tmp.bak",
               tmp / "foto_cutout.tmp", tmp / "sub" / "foto_cutout.png.tmp"]
    for p in mine + foreign:
        p.write_bytes(b"residuo")
    ok = check("nome del .tmp come in process_file", pipeline.temp_path(foto) == mine[0], str(pipeline.temp_path(foto)))
    pipeline.remove_stale_temps([foto, altra])
    ok &= check("i .tmp del lotto tolti", not any(p.exists() for p in mine), str([p for p in mine if p.exists()]))
    ok &= check("gli altri file restano", all(p.exists() for p in foreign), str([p for p in foreign if not p.exists()]))
    # Una cartella con quel nome non si tocca, e un errore non ferma niente.
    (tmp / "cartella_cutout.png.tmp").mkdir()
    pipeline.remove_stale_temps([tmp / "cartella.jpg", tmp / "manca" / "x.jpg"])
    ok &= check("cartella omonima intatta", (tmp / "cartella_cutout.png.tmp").is_dir())
    return bool(ok)


def test_rimuovi_cache_scartata(tmp: Path) -> bool:
    print("`rimuovi` con un repository che scan_cache_dir scarta (file sciolto in snapshots/)")
    cache = tmp / "hub"
    cache.mkdir()
    env = _hub_env(cache)
    cat = _fake_catalog(tmp)
    _write_fake_snapshot(cache)
    snaps = cache / f"models--{FAKE_REPO.replace('/', '--')}" / "snapshots"
    (snaps / "sciolto.txt").write_bytes(b"rende illeggibile il repository")
    # Fuori dalla cache, raggiunto da una giunzione dentro la snapshot: non va seguito.
    outside = tmp / "fuori"
    outside.mkdir()
    (outside / "da_non_toccare.bin").write_bytes(b"x" * 10)
    junction = snaps / FAKE_REV / "giunzione"
    made = subprocess.run(["cmd", "/c", "mklink", "/J", str(junction), str(outside)],
                          capture_output=True).returncode == 0
    events, err, code = run_command(["rimuovi", "mini", "--catalogo", str(cat)], env)
    ok = check("removed e done, uscita 0",
               code == 0 and events and events[0]["event"] == "removed" and events[-1] == {"event": "done"},
               f"{events} {err[-500:]}")
    ok &= check("byte liberati contati", bool(events) and events[0].get("freed_bytes", 0) >= sum(len(v) for v in FAKE_FILES.values()),
                str(events[:1]))
    ok &= check("snapshot tolta", not (snaps / FAKE_REV).exists())
    ok &= check("il file sciolto resta (non e' nostro)", (snaps / "sciolto.txt").exists())
    if made:
        ok &= check("la giunzione non e' stata seguita", (outside / "da_non_toccare.bin").exists())
    else:
        print("  [salto] giunzione non creata")
    events, _, _ = run_command(["modelli", "--catalogo", str(cat)], env)
    ok &= check("dopo: non installato", bool(events) and events[0].get("installed") is False, str(events))
    return bool(ok)


def main() -> int:
    for p in (REAL_PHOTO, SYNTH_PHOTO):
        if not p.exists():
            print(f"ERRORE: manca {p}")
            return 2
    results = []
    for fn in (test_batch, test_cancel, test_bit_identical, test_onnx_backend,
               test_files_from_and_tmp, test_skip, test_messages, test_lingua, test_catalogo,
               test_modelli_rimuovi, test_scarica, test_scarica_annulla, test_scarica_errori,
               test_revisioni_fissate, test_catalogo_percorsi, test_catalogo_incluso_rotto,
               test_gestione_guasti, test_scarica_spazio, test_scarica_revisione, test_forza_gpu,
               test_device_vero, test_fatal_imprevisto, test_withoutbg_pigro, test_scrittura,
               test_stesso_output, test_tmp_rimasti, test_rimuovi_cache_scartata):
        with tempfile.TemporaryDirectory() as tmp:
            try:
                results.append(fn(Path(tmp)))
            except Exception:  # noqa: BLE001
                import traceback

                print(f"  [FAIL] eccezione in {fn.__name__}")
                traceback.print_exc()
                results.append(False)
        print()
    print("=" * 60)
    if all(results):
        print(f"Tutti i {len(results)} gruppi di test del motore passati.")
        return 0
    print(f"{sum(results)}/{len(results)} gruppi passati.")
    return 1


if __name__ == "__main__":
    sys.exit(main())
