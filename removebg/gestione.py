"""I comandi di gestione dei modelli: `modelli`, `scarica <chiave>`, `rimuovi <chiave>`.

Si lanciano come l'elaborazione (`python -m removebg modelli`) e rispettano lo stesso
contratto: una riga JSON per evento sullo stdout, tutto il resto su stderr, i messaggi
`fatal` scritti per l'utente (uscita 2). Eventi (docs/FASE-2E-MODELLI.md §2):

    modelli    model (key, installed, size_bytes, revision) per ogni voce, poi done
    scarica    download_start (key, total_bytes), download_progress (key, done_bytes,
               total_bytes; al piu' 4 al secondo), download_done (key, size_bytes,
               already_present: true se la revisione era gia' completa e non si e' scaricato niente);
               download_cancelled (key) se arriva `cancel` su stdin (uscita 1);
               fatal (message) se non riesce (uscita 2)
    rimuovi    removed (key, freed_bytes), poi done

`scarica` prende solo la revisione fissata dal catalogo (`snapshot_download(repo,
revision=...)`, con i soli file che servono al caricatore): un download interrotto lascia i
pezzi `.incomplete` nella cache e il successivo riprende da li'. Il modello e' "scaricato"
solo se la cartella della revisione e' completa (catalogo.is_installed).

Un solo download per volta (lo garantisce l'app): a download riuscito `scarica` toglie tutti i
`.incomplete` del repository, che altrimenti sarebbero spazio perso; `rimuovi` li toglie solo
se non resta nessun'altra revisione.
"""

from __future__ import annotations

import fnmatch
import os
import shutil
import sys
import threading
import time
from pathlib import Path
from typing import Callable

from removebg import catalogo, testi

# Su un PC senza collegamenti simbolici (Windows senza modalita' sviluppatore) la libreria
# avvisa a ogni download: il dettaglio non serve nel log. Va impostata prima dell'import.
os.environ.setdefault("HF_HUB_DISABLE_SYMLINKS_WARNING", "1")
# Senza xet il download e' un normale HTTP: la dimensione del file in scrittura cresce di
# continuo (la barra scorre) e un download annullato riprende da dove era. Con xet il file
# compare a salti di decine di MB e un annullamento perde tutto; la velocita' e' la stessa
# (misurato: 178 MB in 11 s in entrambi i modi).
os.environ.setdefault("HF_HUB_DISABLE_XET", "1")

COMMANDS = ("modelli", "scarica", "rimuovi")
# Il `fatal` di un guasto inatteso nel comando (il dettaglio e il traceback vanno su stderr):
# la chiave del testo in testi.py.
FAILURE_TEXTS = {"modelli": "list_failed", "scarica": "download_failed", "rimuovi": "remove_failed"}
PROGRESS_INTERVAL_S = 0.25  # al piu' ~4 eventi al secondo
_NETWORK_HINTS = ("connectionerror", "max retries", "getaddrinfo", "name resolution",
                  "temporary failure", "timed out", "connection error", "connecterror",
                  "offline mode", "network is unreachable")


def _fatal(emit: Callable, message: str) -> int:
    emit("fatal", message=message)
    return 2


def _find(entries: list[catalogo.Entry], key: str) -> catalogo.Entry | None:
    return next((e for e in entries if e.key == key), None)


def cmd_modelli(entries: list[catalogo.Entry], emit: Callable) -> int:
    for e in entries:
        installed = catalogo.is_installed(e)
        emit("model", key=e.key, installed=installed,
             size_bytes=catalogo.installed_size(e) if installed else 0, revision=e.revision)
    emit("done")
    return 0


# ---------------------------------------------------------------- rimuovi


def _remove_snapshot(cache: Path, snap: Path) -> int:
    """Toglie `snap` (snapshots/<revisione>) e restituisce i byte liberati. La cartella
    snapshots/ deve stare davvero dentro la cache (`inside`, risolve i collegamenti dei
    genitori); se `snap` stessa e' un collegamento (symlink, giunzione) si toglie solo il
    collegamento. Dentro, shutil.rmtree non segue symlink e giunzioni (Python >= 3.8): dei
    collegamenti ai blob se ne va il collegamento, non il blob."""
    catalogo.inside(cache, snap.parent)
    if snap.is_symlink() or snap.is_junction():
        try:
            os.unlink(snap)
        except (IsADirectoryError, PermissionError):
            os.rmdir(snap)  # una giunzione (o un symlink a cartella) si toglie come cartella vuota
        return 0
    freed = 0
    for root, _dirs, files in os.walk(snap):  # non entra in symlink e giunzioni (Python >= 3.12)
        for name in files:
            p = Path(root, name)
            try:
                if not p.is_symlink():
                    freed += p.stat().st_size
            except OSError:
                pass
    shutil.rmtree(snap)  # un errore (file aperto altrove) arriva a _manage: fatal, niente `removed`
    return freed


def cmd_rimuovi(entry: catalogo.Entry, emit: Callable) -> int:
    from huggingface_hub import scan_cache_dir

    freed = 0
    cache = catalogo.hub_cache()
    if cache.is_dir():
        info = scan_cache_dir(cache)
        for repo in info.repos:
            if repo.repo_type != "model" or repo.repo_id != entry.repo:
                continue
            if any(r.commit_hash == entry.revision for r in repo.revisions):
                strategy = info.delete_revisions(entry.revision)
                freed += strategy.expected_freed_size
                strategy.execute()
                # huggingface_hub registra e ignora gli errori di cancellazione (file aperto
                # altrove): senza questo controllo diremmo `removed` con il modello ancora li'.
                if catalogo.snapshot_dir(entry).exists():
                    raise OSError(f"{catalogo.snapshot_dir(entry)} non e' stato cancellato")
    # scan_cache_dir scarta con un warning un repository che non sa leggere (cartella
    # malformata, per esempio un file sciolto in snapshots/): huggingface_hub non cancella
    # niente. Allora si toglie a mano la sola cartella della revisione, senza seguire
    # collegamenti, e si ricontrolla: senza questo il modello non si potrebbe piu' rimuovere.
    snap = catalogo.snapshot_dir(entry)
    if snap.exists() or snap.is_symlink() or snap.is_junction():
        freed += _remove_snapshot(cache, snap)
    if snap.exists() or snap.is_symlink() or snap.is_junction():
        raise OSError(f"{snap} non e' stato cancellato")
    # Senza altre revisioni la cartella del repository non serve piu': togliere anche i
    # pezzi `.incomplete` di un download annullato, che nessuna revisione elenca.
    rdir = catalogo.repo_dir(entry.repo)
    snaps = rdir / "snapshots"
    if rdir.is_dir() and not (snaps.is_dir() and any(snaps.iterdir())):
        for p in rdir.rglob("*"):
            try:
                if p.is_file():
                    freed += p.stat().st_size
            except OSError:
                pass
        shutil.rmtree(rdir)  # un errore (file aperto altrove) arriva a _manage: fatal, niente `removed`
        locks = cache / ".locks" / rdir.name
        if locks.exists():
            shutil.rmtree(locks, ignore_errors=True)  # solo i file di lock: non contano
        if rdir.exists():
            raise OSError(f"{rdir} non e' stato cancellato del tutto")
    emit("removed", key=entry.key, freed_bytes=freed)
    emit("done")
    return 0


# ---------------------------------------------------------------- scarica


def _blob_sizes(entry: catalogo.Entry) -> dict[str, int]:
    blobs = catalogo.repo_dir(entry.repo) / "blobs"
    sizes: dict[str, int] = {}
    if blobs.is_dir():
        for p in blobs.iterdir():
            try:
                sizes[p.name] = p.stat().st_size
            except OSError:
                pass
    return sizes


def _bytes_done(entry: catalogo.Entry, wanted: list[tuple[str, int, str | None]]) -> int:
    """I byte gia' scaricati dei file `wanted` (nome, dimensione, sha256 LFS o None).

    Si guarda il disco, perche' dove i collegamenti simbolici non ci sono (Windows senza
    modalita' sviluppatore) un file finito sparisce da `blobs/` e compare in `snapshots/`: un
    file LFS vale intero se il suo blob c'e', altrimenti quanto pesa il suo `.incomplete`;
    gli altri file valgono interi se stanno nella cartella della revisione. I `.incomplete`
    che non si riconoscono (file non LFS grandi) si sommano cosi' come sono."""
    blobs = _blob_sizes(entry)
    snap = catalogo.snapshot_dir(entry)
    done = 0
    claimed: set[str] = set()
    for name, size, sha in wanted:
        if sha is not None:
            if sha in blobs:
                done += size
                claimed.add(sha)
                continue
            partial = [k for k in blobs if k.startswith(sha + ".") and k.endswith(".incomplete")]
            if partial:
                done += min(size, blobs[partial[0]])
                claimed.add(partial[0])
                continue
        if (snap / name).exists():
            done += size
    done += sum(v for k, v in blobs.items() if k.endswith(".incomplete") and k not in claimed)
    return done


def _free_space(path: Path) -> int:
    while not path.exists() and path != path.parent:
        path = path.parent
    return shutil.disk_usage(path).free


def _download_message(exc: BaseException, entry: catalogo.Entry) -> str:
    """Il testo di `fatal` quando il download fallisce: una frase per l'utente. Il dettaglio
    (tipo, traceback) va su stderr. Nel dubbio il messaggio generico."""
    seen, e, detail = set(), exc, []
    while e is not None and id(e) not in seen:
        seen.add(id(e))
        detail.append(f"{type(e).__name__} {e}")
        e = e.__cause__ or e.__context__
    text = " ".join(detail).lower()
    if any(isinstance(x, OSError) and getattr(x, "errno", None) == 28 for x in
           (exc, exc.__cause__, exc.__context__)) or "no space left" in text:
        return testi.text("download_no_space")
    if any(h in text for h in _NETWORK_HINTS):
        return testi.text("download_network")
    return testi.text("download_failed_named", name=entry.name)


def cmd_scarica(entry: catalogo.Entry, emit: Callable, cancelled: Callable[[], bool]) -> int:
    from removebg.__main__ import _log_failure  # stesso log degli altri guasti

    patterns = catalogo.DOWNLOAD_PATTERNS.get(entry.loader)
    if patterns is None:
        return _fatal(emit, testi.text("not_downloadable", name=entry.name))

    if catalogo.is_installed(entry):
        size = catalogo.installed_size(entry)
        emit("download_start", key=entry.key, total_bytes=size)
        emit("download_progress", key=entry.key, done_bytes=size, total_bytes=size)
        emit("download_done", key=entry.key, size_bytes=size, already_present=True)
        return 0

    state: dict = {"total": None, "error": None, "finished": False, "wanted": []}

    def work() -> None:
        try:
            from huggingface_hub import HfApi, constants, snapshot_download

            # Pezzi da 256 KiB invece dei 10 MiB di default: la dimensione del file in
            # scrittura (e quindi la barra) cresce di continuo, non a scatti di 10 MB.
            constants.DOWNLOAD_CHUNK_SIZE = 256 * 1024

            total = int(entry.size_mb * 1_000_000)
            try:
                info = HfApi().model_info(entry.repo, revision=entry.revision, files_metadata=True)
                state["wanted"] = [
                    (s.rfilename, s.size or 0, s.lfs.sha256 if s.lfs is not None else None)
                    for s in info.siblings
                    if any(fnmatch.fnmatch(s.rfilename, pat) for pat in patterns)]
                total = sum(size for _, size, _ in state["wanted"])
            except Exception as exc:  # noqa: BLE001 — il totale e' solo informativo
                print(f"scarica: dimensione non letta ({type(exc).__name__}: {exc})", file=sys.stderr)
            state["total"] = total
            # Spazio per cio' che manca (+10%): i byte gia' presenti, per esempio i `.incomplete`
            # di un download annullato che riprende, non servono una seconda volta.
            missing = max(0, total - _bytes_done(entry, state["wanted"]))
            if _free_space(catalogo.hub_cache()) < int(missing * 1.1):
                raise OSError(28, "No space left on device")
            # Su Windows senza i privilegi per i collegamenti simbolici huggingface_hub scopre di
            # non poterli usare al primo tentativo, e il controllo non e' protetto da un
            # lucchetto: scaricando piu' file insieme un secondo thread lo crede riuscito e
            # fallisce (WinError 1314). Lo si fa una volta, qui, prima dei thread.
            try:
                from huggingface_hub.file_download import are_symlinks_supported  # API non pubblica

                are_symlinks_supported(catalogo.repo_dir(entry.repo))
            except ImportError:
                pass
            snapshot_download(repo_id=entry.repo, revision=entry.revision, allow_patterns=patterns)
        except BaseException as exc:  # noqa: BLE001 — si riferisce al thread principale
            state["error"] = exc
        finally:
            state["finished"] = True

    thread = threading.Thread(target=work, daemon=True)
    thread.start()

    started = False
    total = 0
    last_done = -1
    last_emit = 0.0
    while True:
        if cancelled():
            emit("download_cancelled", key=entry.key)
            # Il download gira in un thread che non si puo' fermare con grazia: si esce
            # subito. I pezzi `.incomplete` restano e il prossimo `scarica` riprende da li'.
            sys.stdout.flush()
            sys.stderr.flush()
            os._exit(1)
        if not started and state["total"] is not None:
            total = state["total"]
            emit("download_start", key=entry.key, total_bytes=total)
            started = True
        if started and time.monotonic() - last_emit >= PROGRESS_INTERVAL_S:
            done = min(_bytes_done(entry, state["wanted"]), total)
            if done != last_done and not state["finished"]:
                emit("download_progress", key=entry.key, done_bytes=done, total_bytes=total)
                last_done = done
            last_emit = time.monotonic()
        if state["finished"]:
            break
        time.sleep(0.05)

    thread.join()
    if state["error"] is not None:
        _log_failure("scarica", state["error"])
        return _fatal(emit, _download_message(state["error"], entry))
    if not catalogo.is_installed(entry):
        return _fatal(emit, testi.text("download_incomplete", name=entry.name))
    # I `.incomplete` di tentativi annullati che nessuno ha ripreso: ormai sono solo spazio perso.
    for p in (catalogo.repo_dir(entry.repo) / "blobs").glob("*.incomplete"):
        try:
            p.unlink()
        except OSError:
            pass
    size = catalogo.installed_size(entry)
    emit("download_progress", key=entry.key, done_bytes=total, total_bytes=total)
    emit("download_done", key=entry.key, size_bytes=size, already_present=False)
    return 0
