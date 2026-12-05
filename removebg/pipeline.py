"""Una foto, dall'apertura al PNG scritto: il percorso di prodotto.

E' la stessa sequenza che il banco di prova esegue in `run_bakeoff.main`, senza
anteprime, metriche e crop:

    load_image -> predict -> refine_alpha -> estimate_foreground -> save_cutout

con due cose in piu' che il banco di prova non ha bisogno di avere:

- **avanzamento** per stadio, che diventa una barra per file nell'app;
- **annullamento** fra uno stadio e l'altro, e dentro `cf` fra un tile e l'altro.

La scrittura e' atomica: il PNG si scrive accanto con suffisso `.tmp` e poi si
rinomina sopra quello vecchio. Cosi' un annullamento o un errore non lasciano mai un
file a meta', e un cutout gia' esistente viene sostituito solo da uno completo.
"""

from __future__ import annotations

import errno
import os
import time
from pathlib import Path
from typing import Callable

from removebg import refine, testi
from removebg.presets import Preset

# Profondita' del PNG di uscita. 16 e non 8: dopo la foreground estimation i valori
# sono continui e a 8 bit i gradienti morbidi fanno banding (refine.save_cutout).
BIT_DEPTH = 16


class UserError(RuntimeError):
    """Un errore con un messaggio scritto per l'utente: il motore lo passa cosi' com'e' nel
    `file_error`. Ogni altra eccezione (anche un RuntimeError di una libreria) e' un guasto
    inatteso, e l'utente legge una frase generica."""


class Cancelled(Exception):
    """L'utente ha annullato mentre questa foto era in lavorazione."""


def output_path(source: Path) -> Path:
    """`foto.jpg` -> `foto_cutout.png`, nella stessa cartella. Se esiste si sovrascrive."""
    return source.with_name(f"{source.stem}_cutout.png")


def temp_path(source: Path) -> Path:
    """Il file in scrittura per `source`: `foto_cutout.png.tmp`, rinominato a salvataggio finito."""
    out = output_path(source)
    return out.with_name(out.name + ".tmp")


def remove_stale_temps(sources: list[Path]) -> None:
    """All'inizio di un lotto: toglie i `.tmp` rimasti da un motore chiuso a forza durante il
    salvataggio, ma solo quelli che questo lotto stesso userebbe (`temp_path` di ogni file).
    Best effort: un file che non si toglie si ritenta in `process_file`."""
    for source in sources:
        tmp = temp_path(source)
        try:
            if tmp.is_file() and not tmp.is_symlink():
                tmp.unlink()
        except OSError:
            pass


def _load(source: Path):
    """`refine.load_image` con messaggi per l'utente: l'errore grezzo di PIL e' in inglese e
    contiene il percorso come repr Python (backslash raddoppiati), e finisce sulla riga dell'app.
    I messaggi sono UserError: il motore li passa cosi' come sono, senza il nome del tipo."""
    try:
        return refine.load_image_with_alpha(str(source))
    except refine.ImageTooLarge:
        raise UserError(testi.text("image_too_large")) from None
    except FileNotFoundError:
        raise UserError(testi.text("file_not_found")) from None
    except PermissionError:
        raise UserError(testi.text("access_denied")) from None
    # UnidentifiedImageError e' un OSError; un file troncato da' OSError durante la
    # decodifica; alcuni formati rotti danno ValueError o SyntaxError dentro PIL.
    except (OSError, ValueError, SyntaxError):
        raise UserError(testi.text("invalid_image")) from None


def _write_error(exc: OSError) -> UserError:
    if exc.errno == errno.ENOSPC:
        return UserError(testi.text("disk_full"))
    return UserError(testi.text("cannot_write_folder"))


def process_file(
    source: Path,
    model,
    preset: Preset,
    emit: Callable[..., None],
    should_cancel: Callable[[], bool],
) -> tuple[Path, dict[str, float]]:
    """Elabora una foto e restituisce il percorso del cutout e i tempi per stadio.

    `emit("progress", stage=..., fraction=..., eta_s=...)` viene chiamata all'inizio
    di ogni stadio; durante `cf` anche dopo ogni tile, con la stima del tempo che
    manca. `should_cancel()` viene interrogata fra gli stadi e, dentro `cf`, prima di
    ogni tile: se torna True si solleva `Cancelled`.
    """
    timings: dict[str, float] = {}

    def check() -> None:
        if should_cancel():
            raise Cancelled

    def stage(name: str) -> float:
        check()
        emit("progress", stage=name, fraction=0.0, eta_s=None)
        return time.perf_counter()

    out = output_path(source)
    tmp = temp_path(source)
    # Un .tmp rimasto da un motore ucciso di forza non deve sopravvivere al file
    # successivo, nemmeno se questo fallisce prima di arrivare a scrivere.
    tmp.unlink(missing_ok=True)

    t = stage("load")
    image, exif, icc, source_alpha = _load(source)
    timings["load"] = time.perf_counter() - t

    t = stage("inference")
    alpha_coarse, _ = model.predict(image)
    timings["inference"] = time.perf_counter() - t

    def cf_progress(done: int, total: int, spent: float, estimate: float | None) -> None:
        emit(
            "progress",
            stage="refine",
            fraction=done / total,
            eta_s=None if estimate is None else max(estimate - spent, 0.0),
        )

    t = stage("refine")
    try:
        result = refine.refine_alpha(
            image,
            alpha_coarse,
            method=preset.refine,
            progress=cf_progress,
            should_cancel=should_cancel,
        )
    except refine.CfCancelled:
        raise Cancelled from None
    timings["refine"] = time.perf_counter() - t

    # Una foto gia' trasparente (RGBA, LA, P con trasparenza) resta trasparente dove lo era:
    # l'alpha finale e' quello del modello per quello originale.
    alpha = result.alpha if source_alpha is None else result.alpha * source_alpha

    t = stage("foreground")
    foreground = refine.estimate_foreground(image, alpha)
    timings["foreground"] = time.perf_counter() - t

    t = stage("save")
    try:
        try:
            refine.save_cutout(str(tmp), foreground, alpha, exif=exif, icc=icc, bit_depth=BIT_DEPTH)
        except OSError as exc:
            # Cartella di sola lettura, scheda SD protetta, rete che non risponde, disco pieno.
            raise _write_error(exc) from None
        # Ultimo punto in cui annullare ha ancora senso: dopo la rinomina il cutout
        # e' consegnato.
        check()
        try:
            os.replace(tmp, out)
        except PermissionError:
            if out.exists() and not os.access(out, os.W_OK):
                raise UserError(testi.text("output_read_only", name=out.name)) from None
            # Windows non sostituisce un file aperto altrove (anteprima, editor): il
            # messaggio grezzo ("[WinError 5]") non direbbe all'utente cosa fare.
            raise UserError(testi.text("output_open_elsewhere", name=out.name)) from None
        except OSError as exc:
            raise _write_error(exc) from None
    finally:
        if tmp.exists():
            tmp.unlink()
    timings["save"] = time.perf_counter() - t

    return out, timings
