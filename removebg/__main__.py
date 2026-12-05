"""Il motore: `python -m removebg --preset normale foto1.jpg foto2.jpg ...`
oppure `python -m removebg --preset normale --files-from elenco.txt`

Lo lancia l'app C# (Fase 2c), come FileConverter lancia ffmpeg: un processo per
lotto, che carica il modello una volta, elabora i file in fila ed esce. All'uscita
la RAM torna libera, che e' un requisito e non un effetto collaterale.

**Il contratto e' lo stdout**: una riga JSON per evento, e nient'altro. Tutto il
resto (log, warning di transformers, stampe del codice remoto di BiRefNet) va su
stderr: il descrittore 1 viene rediretto sul 2 prima di importare qualunque cosa,
cosi' nemmeno una `print` di una libreria puo' sporcare il canale degli eventi.

Eventi, nell'ordine:

    start           files, preset, model, refine, device, device_reason, backend,
                    backend_reason, hf_offline
    model_loading   model
    model_ready     seconds, dtype
    file_start      index, path
    progress        index, stage (load|inference|refine|foreground|save), fraction, eta_s
    file_done       index, path, output, seconds, stages
    file_error      index, path, message
    file_cancelled  index, path
    done            ok, failed, cancelled, seconds
    fatal           message          (il lotto non puo' partire o un guasto non previsto
                                      fuori dai singoli file; uscita 2)

**Annullamento**: una riga `cancel` su stdin annulla tutto il lotto; una riga
`skip <indice>` (indice del file nel lotto, base 0) annulla un file solo: se e' in corso
si ferma al primo punto utile, se non e' iniziato diventa `file_cancelled` senza
`file_start`, se e' gia' finito (o l'indice non esiste) e' ignorata. I file saltati
contano in `done.cancelled`. Un file in corso si ferma al primo punto utile (fra uno
stadio e l'altro, o fra due tile di `cf`) senza lasciare file parziali; con `cancel` i
file non ancora iniziati diventano `file_cancelled`. Se la pipe di stdin
si chiude dall'altra parte (l'app che ci ha lanciato non c'e' piu') vale come
annullamento: nessuno aspetta il risultato, e la RAM va liberata.

**Elenco dei file**: posizionali, oppure `--files-from elenco.txt` (un percorso per
riga, UTF-8 con o senza BOM, righe vuote ignorate). Con entrambi, prima i posizionali
e poi l'elenco; almeno una delle due fonti e' obbligatoria.

Un file che fallisce non ferma il lotto: produce `file_error` e si passa al successivo.
Prima di elaborare un file il motore cancella l'eventuale `<nome>_cutout.png.tmp`
rimasto da un'esecuzione interrotta di forza. Se il cutout di destinazione e' aperto
in un altro programma (Windows non lo lascia sostituire) il `file_error` lo dice:
"... e' aperto in un altro programma", e il file aperto resta intatto. Il `message`
di `file_error` e di `fatal` e' per l'utente: una frase breve in italiano o in inglese
(`removebg/testi.py`: `BACKDROPPED_LANG`, altrimenti la lingua di Windows); un guasto
inatteso da' una frase generica, e il dettaglio tecnico va su stderr.

**Gestione dei modelli** (Fase 2e, comandi a parte, stesso contratto dello stdout; vedi
`removebg/gestione.py`): `modelli`, `scarica <chiave>`, `rimuovi <chiave>`, tutti con
`--catalogo <percorso>` opzionale (anche l'elaborazione lo accetta: altrimenti
`removebg/catalogo.json`).

Codici di uscita: 0 tutto riuscito, 1 almeno un file fallito o annullato, 2 fatale.
"""

from __future__ import annotations

import argparse
import dataclasses
import json
import os
import sys
import time
from pathlib import Path


def _claim_stdout():
    """Tiene lo stdout vero per gli eventi e manda tutto il resto su stderr."""
    sys.stdout.flush()
    events_fd = os.dup(1)
    os.dup2(2, 1)
    sys.stdout = sys.stderr
    # ensure_ascii (il default di json.dumps) rende ogni riga ASCII puro: niente
    # dipendenza dalla code page della console o dalla codifica scelta dal lettore.
    return os.fdopen(events_fd, "w", encoding="ascii", buffering=1, newline="\n")


class _StdinCommands:
    """I comandi su stdin (`cancel`, `skip <indice>`), **senza mai bloccarsi in lettura**.

    La versione ovvia -- un thread che fa `for line in sys.stdin` -- pianta il motore
    su Windows. Misurato con faulthandler: con stdin collegato a una pipe, il thread
    principale restava fermo per sempre caricando la DLL di numpy. Una ReadFile
    sincrona pendente su una pipe blocca ogni GetFileType sullo stesso handle, e il
    runtime C di una DLL lo chiama sugli handle standard quando si inizializza. Da
    console non succede, per questo una prova a mano passava.

    Quindi niente thread e niente letture in attesa: quando serve sapere se annullare
    si sbircia la pipe con PeekNamedPipe e si legge solo cio' che c'e' gia'.
    Fuori da Windows, o se stdin non e' una pipe, i comandi non sono disponibili.

    Le righe si analizzano solo quando sono complete (terminate da a-capo): una riga puo'
    arrivare spezzata fra due letture, e il resto resta nel buffer finche' non arriva.
    """

    def __init__(self) -> None:
        self.cancelled = False
        self.skipped: set[int] = set()
        self._handle = None
        self._buffer = b""
        if sys.platform != "win32" or sys.stdin is None:
            return
        import ctypes
        import msvcrt

        try:
            handle = msvcrt.get_osfhandle(sys.stdin.fileno())
        except (OSError, ValueError):
            return
        file_type_pipe = 3
        if ctypes.windll.kernel32.GetFileType(ctypes.c_void_p(handle)) == file_type_pipe:
            self._handle = handle

    def __call__(self) -> bool:
        """Annullare tutto il lotto?"""
        self._poll()
        return self.cancelled

    def is_skipped(self, index: int) -> bool:
        """Il file `index` e' stato saltato con `skip`? (Un indice gia' finito o
        inesistente resta nell'insieme ma nessuno lo chiede piu': e' ignorato.)"""
        self._poll()
        return index in self.skipped

    def _poll(self) -> None:
        if self._handle is None:
            return
        import ctypes
        from ctypes import wintypes

        kernel32 = ctypes.windll.kernel32
        handle = ctypes.c_void_p(self._handle)
        available = wintypes.DWORD()
        if not kernel32.PeekNamedPipe(handle, None, 0, None, ctypes.byref(available), None):
            # ERROR_BROKEN_PIPE: chi scriveva su stdin ha chiuso o e' morto.
            self.cancelled = True
            return
        if not available.value:
            return
        buf = ctypes.create_string_buffer(available.value)
        read = wintypes.DWORD()
        if not kernel32.ReadFile(handle, buf, available.value, ctypes.byref(read), None):
            return
        self._buffer += buf.raw[: read.value]
        # Solo righe complete; il pezzo finale senza a-capo aspetta la prossima lettura.
        *lines, self._buffer = self._buffer.split(b"\n")
        for raw in lines:
            line = raw.strip().decode("ascii", errors="replace")
            if line == "cancel":
                self.cancelled = True
            elif line.startswith("skip "):
                try:
                    self.skipped.add(int(line[5:]))
                except ValueError:
                    pass  # comando malformato: si ignora


def _log_failure(what: str, exc: BaseException) -> None:
    """Tipo, messaggio e traceback completi su stderr, cioe' nel log dell'app. Mai un guasto
    del log deve far cadere il motore: una pipe chiusa si ignora."""
    try:
        import traceback

        print(f"{what}: {type(exc).__name__}: {exc}", file=sys.stderr)
        traceback.print_exception(type(exc), exc, exc.__traceback__, file=sys.stderr)
        sys.stderr.flush()
    except OSError:
        pass


def _is_out_of_memory(exc: BaseException) -> bool:
    """MemoryError, torch.OutOfMemoryError / torch.cuda.OutOfMemoryError (per nome, senza
    importare torch) e il RuntimeError "CUDA out of memory" delle versioni vecchie."""
    if isinstance(exc, MemoryError):
        return True
    if any(c.__name__ == "OutOfMemoryError" for c in type(exc).__mro__):
        return True
    return isinstance(exc, RuntimeError) and "out of memory" in str(exc).lower()


def _file_error_message(exc: Exception) -> str:
    """Il testo di `file_error`, che l'app mostra sulla riga del file.

    Passano cosi' come sono solo gli `UserError` della pipeline (scritti per l'utente). Ogni
    altra eccezione, anche un RuntimeError di una libreria, e' un guasto inatteso: l'utente
    legge una frase senza gergo (il nome del file e' gia' sulla riga) e il dettaglio completo,
    con il tipo Python e il traceback, va su stderr, cioe' nel log dell'app. Nel dubbio, il
    messaggio generico.
    """
    from removebg import testi
    from removebg.pipeline import UserError

    if isinstance(exc, UserError):
        return str(exc)
    _log_failure("file_error", exc)
    if _is_out_of_memory(exc):
        return testi.text("memory_photo")
    return testi.text("unexpected")


_NETWORK_HINTS = ("connectionerror", "max retries", "getaddrinfo", "name resolution",
                  "temporary failure", "timed out", "connection error")


def _chain(exc: BaseException):
    seen = set()
    while exc is not None and id(exc) not in seen:
        seen.add(id(exc))
        yield exc
        exc = exc.__cause__ or exc.__context__


def _onnx_files_missing(exc: BaseException) -> bool:
    """Il guasto di registry (backend onnx): onnxruntime non importabile o export mancante. Non
    basta che nel testo ci sia "onnx": "onnxruntime ha attivato X, non la CPU" e' un altro guasto."""
    for e in _chain(exc):
        if isinstance(e, ImportError) and (getattr(e, "name", None) or "").split(".")[0] == "onnxruntime":
            return True
        text = str(e)
        if text.startswith("onnxruntime non installato") or "va esportato con bakeoff/export_onnx.py" in text:
            return True
    return False


def _fatal_message(exc: Exception, preset_key: str) -> str:
    """Il testo di `fatal` (il modello non si carica): una frase per l'utente. Il dettaglio
    tecnico (tipo Python, repo, percorsi, traceback) va su stderr, cioe' nel log dell'app. Nel
    dubbio il messaggio generico, che non afferma nessuna causa."""
    from removebg import testi

    _log_failure("fatal", exc)
    detail = " ".join(f"{type(e).__name__} {e}" for e in _chain(exc)).lower()
    quality = testi.quality(preset_key)
    if any(_is_out_of_memory(e) for e in _chain(exc)):
        return testi.text("memory_quality", quality=quality)
    if _onnx_files_missing(exc):
        return testi.text("app_files_missing")
    if any(hint in detail for hint in _NETWORK_HINTS):
        return testi.text("network")
    return testi.text("prepare_quality", quality=quality)


def _manage(argv: list[str]) -> int:
    """`modelli`, `scarica <chiave>`, `rimuovi <chiave>`: vedi gestione.py."""
    from removebg import catalogo, gestione, testi

    ap = argparse.ArgumentParser(prog="python -m removebg")
    ap.add_argument("comando", choices=gestione.COMMANDS)
    if argv[0] != "modelli":
        ap.add_argument("chiave")
    ap.add_argument("--catalogo", type=Path, metavar="PERCORSO")
    args = ap.parse_args(argv)
    events = _claim_stdout()

    def emit(event: str, **fields) -> None:
        events.write(json.dumps({"event": event, **fields}) + "\n")

    try:
        entries = catalogo.load_catalog(args.catalogo)
    except catalogo.CatalogError as exc:
        emit("fatal", message=str(exc))
        return 2
    try:
        if args.comando == "modelli":
            return gestione.cmd_modelli(entries, emit)
        entry = next((e for e in entries if e.key == args.chiave), None)
        if entry is None:
            emit("fatal", message=testi.text("model_not_in_catalog", key=args.chiave))
            return 2
        if args.comando == "rimuovi":
            return gestione.cmd_rimuovi(entry, emit)
        return gestione.cmd_scarica(entry, emit, _StdinCommands())
    except Exception as exc:  # noqa: BLE001 — il contratto e' fatal + uscita 2, mai un traceback nudo
        _log_failure(args.comando, exc)
        emit("fatal", message=testi.text(gestione.FAILURE_TEXTS[args.comando]))
        return 2


def main() -> int:
    if len(sys.argv) > 1 and sys.argv[1] in ("modelli", "scarica", "rimuovi"):
        return _manage(sys.argv[1:])

    from removebg.presets import PRESETS

    ap = argparse.ArgumentParser(prog="python -m removebg", description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--preset", choices=sorted(PRESETS), default="normale")
    ap.add_argument("--device", choices=["auto", "cpu", "cuda"], default="auto")
    # Fase 5, "Usa la scheda anche se ha poca memoria": con --device auto o cuda la GPU si usa
    # anche sotto la soglia di 6 GB di pick_device (precisione scelta come sempre). Con cpu non conta.
    ap.add_argument("--forza-gpu", action="store_true",
                    help="usa la GPU anche se ha meno di 6 GB di memoria")
    # auto: PyTorch con CUDA, onnxruntime su CPU se l'export c'e' (registry.pick_backend).
    ap.add_argument("--backend", choices=["auto", "torch", "onnx"], default="auto")
    # Per il banco di prova: lo stesso preset con un modello piu' leggero, cosi' i test
    # del motore non pagano minuti di inferenza di hr_matting su CPU. Non e' per l'app.
    ap.add_argument("--model", help=argparse.SUPPRESS)
    ap.add_argument("--catalogo", type=Path, metavar="PERCORSO",
                    help="catalogo dei modelli (default: removebg/catalogo.json)")
    ap.add_argument("--files-from", type=Path, metavar="ELENCO",
                    help="file di testo con un percorso per riga (UTF-8, anche con BOM)")
    ap.add_argument("files", nargs="*", type=Path)
    args = ap.parse_args()

    # L'app C# passa l'elenco in un file: sulla riga di comando un lotto grande
    # sfonderebbe il limite di Windows (32 767 caratteri), e i percorsi con accenti
    # dipenderebbero dalla code page. Prima i posizionali, poi l'elenco.
    paths = list(args.files)
    if args.files_from is not None:
        try:
            lines = args.files_from.read_text(encoding="utf-8-sig").splitlines()
        except OSError as exc:
            ap.error(f"--files-from: {exc}")
        paths += [Path(line.strip()) for line in lines if line.strip()]
    if not paths:
        ap.error("serve almeno un file, posizionale o in --files-from")

    events = _claim_stdout()

    sent: set[str] = set()

    def emit(event: str, **fields) -> None:
        events.write(json.dumps({"event": event, **fields}) + "\n")
        sent.add(event)

    # Da qui ogni guasto non previsto e' un fatal con uscita 2, mai un traceback nudo con
    # uscita 1 (che per l'app vuol dire "almeno un file fallito"). Con il modello gia' pronto
    # il guasto non riguarda piu' la preparazione della qualita': messaggio generico.
    try:
        return _run(args, paths, emit)
    except Exception as exc:  # noqa: BLE001
        try:
            if "model_ready" in sent:
                from removebg import testi

                _log_failure("fatal", exc)
                message = testi.text("fatal_after_load")
            else:
                message = _fatal_message(exc, args.preset)
            emit("fatal", message=message)
        except OSError:
            pass  # l'app non legge piu' gli eventi: resta il log
        return 2


def _run(args: argparse.Namespace, paths: list[Path], emit) -> int:
    """Il lotto, dopo che lo stdout e' degli eventi."""
    from removebg.presets import PRESETS

    commands = _StdinCommands()

    t_batch = time.perf_counter()
    preset = PRESETS[args.preset]
    if args.model:
        preset = dataclasses.replace(preset, model=args.model)

    # registry da solo e' leggero (numpy, cv2): serve a sapere quale repo caricare.
    from removebg import catalogo, registry, testi

    # Il catalogo si legge qui, dopo gli argomenti (registry non lo legge all'import): con un
    # --catalogo valido il catalogo incluso non serve, e se non si legge e' un fatal.
    try:
        registry.set_catalog(args.catalogo)
    except catalogo.CatalogError as exc:
        emit("fatal", message=str(exc))
        return 2
    if preset.model not in registry.SPECS:
        emit("fatal", message=testi.text("model_not_in_catalog", key=preset.model))
        return 2

    # Offline se la revisione del catalogo e' gia' completa nella cache. Online,
    # from_pretrained interroga l'hub per ogni file: di solito costa 1-1,5 s, ma e' arrivato a 21 s (STARTUP-PROFILE.md), e
    # senza rete fallirebbe del tutto. Online resta solo per il primo download.
    hf_offline = os.environ.get("HF_HUB_OFFLINE") == "1"
    entry = registry.CATALOG.get(preset.model)
    if not hf_offline and entry is not None and catalogo.is_installed(entry):
        os.environ["HF_HUB_OFFLINE"] = "1"
        hf_offline = True

    # Le librerie pesanti si importano qui, dopo aver preso lo stdout: anche le loro
    # stampe all'import devono finire su stderr.
    from removebg import pipeline

    if args.device == "auto" and args.backend == "onnx":
        device, half, reason = "cpu", False, "il backend onnx e' solo CPU"
    elif args.device == "auto" or (args.device == "cuda" and args.forza_gpu):
        device, half, reason = registry.pick_device(force_gpu=args.forza_gpu)
    else:
        device, half, reason = args.device, args.device == "cuda", "forzato da --device"
    # Il dispositivo vero: withoutbg gira solo su CPU anche con la GPU (registry.effective_device).
    device, half, only_reason = registry.effective_device(preset.model, device, half, args.backend)
    reason = only_reason or reason

    if args.backend == "auto":
        backend, backend_reason = registry.pick_backend(preset.model, device)
    else:
        backend, backend_reason = args.backend, "forzato da --backend"

    files = [p.resolve() for p in paths]
    # I foto_cutout.png.tmp di un motore chiuso a forza mentre salvava (solo quelli di questo lotto).
    pipeline.remove_stale_temps(files)
    emit("start", files=[str(p) for p in files], preset=preset.key, model=preset.model,
         refine=preset.refine, device=device, device_reason=reason, backend=backend,
         backend_reason=backend_reason, hf_offline=hf_offline)

    emit("model_loading", model=preset.model)
    t = time.perf_counter()
    try:
        model = registry.load(preset.model, device=device, half=half, backend=backend)
    except Exception as exc:  # noqa: BLE001 — senza modello il lotto non parte
        emit("fatal", message=_fatal_message(exc, preset.key))
        return 2
    emit("model_ready", seconds=round(time.perf_counter() - t, 3), dtype=model.dtype)

    ok = failed = cancelled = 0
    # Cutout gia' scritti in questo lotto -> la foto da cui vengono. `foto.jpg` e `foto.png`
    # darebbero lo stesso `foto_cutout.png`: il secondo fallisce invece di sovrascrivere
    # (l'app li ferma gia' all'accodamento; questa e' la riserva).
    produced: dict[str, Path] = {}
    for index, path in enumerate(files):
        # Un file saltato prima di iniziare non emette nemmeno file_start.
        if commands() or commands.is_skipped(index):
            emit("file_cancelled", index=index, path=str(path))
            cancelled += 1
            continue

        emit("file_start", index=index, path=str(path))

        def emit_for_file(event: str, **fields) -> None:
            emit(event, index=index, **fields)

        t = time.perf_counter()
        try:
            first = produced.get(os.path.normcase(str(pipeline.output_path(path))))
            if first is not None and os.path.normcase(str(first)) != os.path.normcase(str(path)):
                raise pipeline.UserError(testi.text("same_output", name=first.name))
            out, stages = pipeline.process_file(
                path, model, preset, emit_for_file,
                lambda: commands() or commands.is_skipped(index))
        except pipeline.Cancelled:
            emit("file_cancelled", index=index, path=str(path))
            cancelled += 1
        except Exception as exc:  # noqa: BLE001 — un file rotto non ferma il lotto
            emit("file_error", index=index, path=str(path), message=_file_error_message(exc))
            failed += 1
        else:
            emit("file_done", index=index, path=str(path), output=str(out),
                 seconds=round(time.perf_counter() - t, 3),
                 stages={k: round(v, 3) for k, v in stages.items()})
            produced[os.path.normcase(str(out))] = path
            ok += 1

    model.unload()
    emit("done", ok=ok, failed=failed, cancelled=cancelled,
         seconds=round(time.perf_counter() - t_batch, 3))
    return 0 if failed == 0 and cancelled == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
