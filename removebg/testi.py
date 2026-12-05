"""I testi per l'utente che il motore manda all'app (il `message` di `fatal` e `file_error`), in
italiano o in inglese.

La lingua si sceglie una volta, all'import:

1. la variabile d'ambiente `BACKDROPPED_LANG` (`it` o `en`; anche `it-IT`, `en_US`...), se c'e'
   ed e' una delle due: serve ai test e all'app per allinearsi;
2. altrimenti la lingua dell'interfaccia di Windows (GetUserDefaultUILanguage): italiano se la
   lingua primaria e' l'italiano, inglese in ogni altro caso; fuori da Windows il locale
   (LC_ALL, LC_MESSAGES, LANG);
3. nel dubbio, inglese.

I messaggi tecnici per il log (stderr) restano in italiano e non passano di qui.
"""

from __future__ import annotations

import os
import sys

LANG_ENV = "BACKDROPPED_LANG"
LANGUAGES = ("it", "en")
_LANG_ITALIAN = 0x10  # lingua primaria di un LANGID (i 10 bit bassi)

_TEXTS: dict[str, tuple[str, str]] = {
    # chiave: (italiano, inglese)
    # pipeline: lettura e scrittura della foto
    "image_too_large": ("Immagine troppo grande.", "Image too large."),
    "file_not_found": ("File non trovato. Potrebbe essere stato spostato o eliminato.",
                       "File not found. It may have been moved or deleted."),
    "access_denied": ("Accesso al file negato.", "Access to the file was denied."),
    "invalid_image": ("Il file non è un'immagine valida oppure è danneggiato.",
                      "The file is not a valid image or is damaged."),
    "disk_full": ("Spazio su disco esaurito.", "The disk is full."),
    "cannot_write_folder": ("Impossibile scrivere nella cartella.", "Can't write to the folder."),
    "output_read_only": ("Impossibile sostituire {name}: il file è di sola lettura.",
                         "Can't replace {name}: the file is read-only."),
    "output_open_elsewhere": (
        "Impossibile salvare {name}: il file è aperto in un altro programma. Chiudilo e riprova.",
        "Can't save {name}: the file is open in another program. Close it and try again."),
    "same_output": ("Stesso file d'uscita di {name}.", "Same output file as {name}."),
    # motore: guasti di un file o del lotto
    "memory_photo": (
        "Memoria insufficiente per questa foto. Chiudi altri programmi o scegli una qualità più bassa.",
        "Not enough memory for this photo. Close other programs or choose a lower quality."),
    "unexpected": ("Errore imprevisto. Dettagli nel log.", "Unexpected error. See the log for details."),
    "fatal_after_load": ("Elaborazione interrotta da un errore imprevisto. Dettagli nel log.",
                         "Processing stopped by an unexpected error. See the log for details."),
    "memory_quality": (
        "Memoria insufficiente per preparare la qualità {quality}. "
        "Chiudi altri programmi o scegli una qualità più bassa.",
        "Not enough memory to prepare {quality} quality. "
        "Close other programs or choose a lower quality."),
    "app_files_missing": ("File dell'app mancanti. Reinstalla l'app.",
                          "App files are missing. Reinstall the app."),
    "network": ("Impossibile scaricare i file necessari. Controlla la connessione a Internet e riprova.",
                "Can't download the required files. Check your internet connection and try again."),
    "prepare_quality": ("Impossibile preparare la qualità {quality}. Dettagli nel log.",
                        "Can't prepare {quality} quality. See the log for details."),
    "model_files_damaged": ("I file del modello sono danneggiati. Rimuovi il modello e scaricalo di nuovo.",
                            "The model files are damaged. Remove the model and download it again."),
    # catalogo
    "model_not_in_catalog": ("Il modello {key} non è nel catalogo.", "Model {key} is not in the catalog."),
    "catalog_unreadable": ("Il catalogo dei modelli non si può leggere.", "Can't read the model catalog."),
    "catalog_unknown_version": (
        "Il catalogo dei modelli è di una versione che questa app non conosce.",
        "The model catalog is a version this app doesn't recognize."),
    # gestione dei modelli
    "list_failed": ("Impossibile leggere l'elenco dei modelli. Dettagli nel log.",
                    "Can't read the model list. See the log for details."),
    "download_failed": ("Impossibile scaricare il modello. Dettagli nel log.",
                        "Can't download the model. See the log for details."),
    "remove_failed": (
        "Impossibile rimuovere il modello. Se un programma lo sta usando, chiudilo e riprova. "
        "Dettagli nel log.",
        "Can't remove the model. If a program is using it, close it and try again. "
        "See the log for details."),
    "download_no_space": (
        "Spazio su disco insufficiente per scaricare questo modello. Libera dello spazio e riprova.",
        "Not enough disk space to download this model. Free up some space and try again."),
    "download_network": (
        "Impossibile scaricare il modello. Controlla la connessione a Internet e riprova.",
        "Can't download the model. Check your internet connection and try again."),
    "download_failed_named": ("Impossibile scaricare il modello {name}. Dettagli nel log.",
                              "Can't download {name}. See the log for details."),
    "not_downloadable": ("Il modello {name} non si scarica da qui.", "{name} can't be downloaded from here."),
    "download_incomplete": ("Il download del modello {name} non è completo. Riprova.",
                            "The download of {name} is incomplete. Try again."),
}

# I nomi delle qualita' (i preset) come li mostra l'app.
_QUALITIES: dict[str, tuple[str, str]] = {
    "veloce": ("Bassa", "Low"),
    "normale": ("Media", "Medium"),
    "massima": ("Alta", "High"),
}


def _code(value: object) -> str | None:
    """`it`, `it-IT`, `it_IT.UTF-8`, `Italian_Italy` -> "it"; lo stesso per l'inglese; altrimenti
    la sola parte prima di `-`/`_`/`.` in minuscolo, o None se vuoto."""
    if not isinstance(value, str) or not value.strip():
        return None
    code = value.strip().lower().replace("-", "_").split(".")[0].split("_")[0]
    return {"italian": "it", "english": "en"}.get(code, code)


def _windows_ui_language() -> str | None:
    try:
        import ctypes

        langid = ctypes.windll.kernel32.GetUserDefaultUILanguage()
    except (AttributeError, OSError):
        return None
    return "it" if (langid & 0x3FF) == _LANG_ITALIAN else "en"


def _posix_language(environ) -> str | None:
    for var in ("LC_ALL", "LC_MESSAGES", "LANG"):
        code = _code(environ.get(var))
        if code is not None:
            return code
    try:
        import locale

        return _code(locale.getlocale()[0])
    except (ValueError, TypeError):
        return None


def detect(environ=None, platform: str | None = None) -> str:
    """La lingua dei testi: `BACKDROPPED_LANG` se e' `it` o `en`, poi quella del sistema; nel
    dubbio `en`. `environ` e `platform` servono ai test."""
    environ = os.environ if environ is None else environ
    forced = _code(environ.get(LANG_ENV))
    if forced in LANGUAGES:
        return forced
    platform = sys.platform if platform is None else platform
    system = _windows_ui_language() if platform == "win32" else _posix_language(environ)
    return "it" if system == "it" else "en"


LANG = detect()


def text(text_key: str, /, **fields: object) -> str:
    """Il testo `text_key` nella lingua scelta, con i campi `{nome}` riempiti."""
    it, en = _TEXTS[text_key]
    return (it if LANG == "it" else en).format(**fields)


def quality(preset_key: str) -> str:
    """Il nome della qualita' del preset (`massima` -> Alta / High); la chiave se sconosciuta."""
    names = _QUALITIES.get(preset_key)
    if names is None:
        return preset_key
    return names[0] if LANG == "it" else names[1]
