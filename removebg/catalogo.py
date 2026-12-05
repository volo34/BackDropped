"""Il catalogo dei modelli: `removebg/catalogo.json` (o il file di `--catalogo`).

E' l'unica fonte dei modelli per il motore e per l'app (docs/FASE-2E-MODELLI.md §1).
Questo modulo e' leggero (nessun import pesante): lo usano `registry` per costruire le
SPECS e i comandi `modelli`/`scarica`/`rimuovi` per sapere cosa c'e' sul disco.

Una voce e' valida se ha `chiave`, `nome`, `caricatore`, `repo`, `risoluzione` (intero > 0)
e una `revisione` fissa (hash del commit, 40 caratteri esadecimali): i BiRefNet si
caricano con trust_remote_code, cioe' eseguono codice Python del repository HuggingFace,
e con la revisione fissata si esegue solo la versione approvata. Una voce non valida, o
con un caricatore che questa versione del motore non conosce, viene scartata (con una
riga su stderr) e le altre restano: un catalogo piu' nuovo del motore non lo rompe.
"""

from __future__ import annotations

import json
import math
import os
import re
import sys
from dataclasses import dataclass, field
from pathlib import Path

from removebg import testi

SCHEMA_VERSION = 1
DEFAULT_CATALOG = Path(__file__).resolve().parent / "catalogo.json"

_REVISION = re.compile(r"[0-9a-f]{40}")
# La chiave e il repository finiscono in percorsi del disco (cache HuggingFace, cartella degli
# export onnx): solo caratteri innocui, niente separatori ne' "..". Il repository e' nella
# forma proprietario/nome di HuggingFace.
_KEY = re.compile(r"[a-z0-9_]+")
_REPO = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9_.-]+")

# I caricatori che una voce del catalogo puo' nominare (un sottoinsieme delle chiavi di
# registry.BUILDERS, che questo modulo non importa; un test lo verifica). `inspyrenet` e'
# un pacchetto pip senza repository ne' revisione: non puo' stare nel catalogo.
LOADERS = ("transformers_seg", "ben2", "nobg_birefnet", "ben3", "withoutbg")

# Quali file di un repository servono a un caricatore: `snapshot_download` scarica solo
# questi (niente immagini di esempio, ne' i formati alternativi che pesano il doppio).
DOWNLOAD_PATTERNS: dict[str, list[str]] = {
    "transformers_seg": ["*.json", "*.py", "model.safetensors"],
    "ben2": ["BEN2.py", "BEN2_Base.pth"],
    # preprocessor_config.json non serve: il caricatore normalizza da se' (ImageNet, lato
    # `risoluzione`), come dice quel file, e from_pretrained legge solo config e pesi.
    "nobg_birefnet": ["config.json", "model.safetensors"],
    "ben3": ["ben3.py", "ben3.pth"],
    # La pipeline a piu' reti (vedi il .onnx.json) e le licenze, senza le immagini di esempio.
    "withoutbg": ["*.onnx", "*.onnx.json", "LICENSE", "THIRD_PARTY_NOTICES.md"],
}

# I file senza i quali la revisione non si usa, per i caricatori che non li leggono dalla config.
_FIXED_FILES: dict[str, list[str]] = {
    "ben2": ["BEN2.py", "BEN2_Base.pth"],
    "nobg_birefnet": ["config.json", "model.safetensors"],
    "ben3": ["ben3.py", "ben3.pth"],
    "withoutbg": [
        "withoutbg-open-weights.onnx", "withoutbg-open-weights.onnx.json",
        "withoutbg-open-weights-backbone.onnx", "withoutbg-open-weights-stroke-edit.onnx",
        "birefnet-general.onnx",
    ],
}


class CatalogError(Exception):
    """Il file del catalogo non si puo' usare (illeggibile, schema sconosciuto). Il testo e'
    per l'utente."""


@dataclass
class Entry:
    """Una voce valida del catalogo."""

    key: str
    name: str
    description: str
    loader: str
    repo: str
    revision: str
    res: int
    size_mb: float
    license: str
    times: dict = field(default_factory=dict)
    soft_alpha: bool = False
    in_selector: bool = False


def _entry(raw: object) -> tuple[Entry | None, str]:
    """(voce, "") se valida, (None, motivo) altrimenti."""
    if not isinstance(raw, dict):
        return None, "non e' un oggetto"
    key = raw.get("chiave")
    if not isinstance(key, str) or not _KEY.fullmatch(key):
        return None, f"chiave non valida {key!r} (solo a-z, 0-9, _)"
    for name in ("nome", "caricatore", "repo"):
        if not isinstance(raw.get(name), str) or not raw[name].strip():
            return None, f"{key}: manca '{name}'"
    repo = raw["repo"]
    if not _REPO.fullmatch(repo) or ".." in repo:
        return None, f"{key}: repository non valido {repo!r}"
    rev = raw.get("revisione")
    if not isinstance(rev, str) or not _REVISION.fullmatch(rev):
        return None, f"{key}: manca la revisione fissa (40 caratteri esadecimali)"
    res = raw.get("risoluzione")
    if not isinstance(res, int) or isinstance(res, bool) or res <= 0:
        return None, f"{key}: 'risoluzione' non valida"
    if raw["caricatore"] not in LOADERS:
        return None, f"{key}: caricatore sconosciuto '{raw['caricatore']}'"
    size = raw.get("dimensione_mb", 0)
    if isinstance(size, bool) or not isinstance(size, (int, float)) or not math.isfinite(size) or size < 0:
        size = 0
    times = raw.get("tempi", {})
    return Entry(
        key=key, name=raw["nome"], description=str(raw.get("descrizione", "")),
        loader=raw["caricatore"], repo=raw["repo"], revision=rev, res=res,
        size_mb=size,
        license=str(raw.get("licenza", "")), times=times if isinstance(times, dict) else {},
        soft_alpha=raw.get("alpha_morbido") is True, in_selector=raw.get("nel_selettore") is True,
    ), ""


def load_catalog(path: Path | str | None = None) -> list[Entry]:
    """Le voci valide del catalogo. Solleva CatalogError se il file non si puo' usare."""
    path = Path(path) if path else DEFAULT_CATALOG
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError) as exc:
        print(f"catalogo {path}: {type(exc).__name__}: {exc}", file=sys.stderr)
        raise CatalogError(testi.text("catalog_unreadable")) from exc
    if not isinstance(data, dict) or data.get("versione_schema") != SCHEMA_VERSION:
        raise CatalogError(testi.text("catalog_unknown_version"))
    items = data.get("modelli")
    if not isinstance(items, list):
        raise CatalogError(testi.text("catalog_unreadable"))
    entries: list[Entry] = []
    seen: set[str] = set()
    for raw in items:
        entry, why = _entry(raw)
        if entry is None:
            print(f"catalogo: voce scartata ({why})", file=sys.stderr)
        elif entry.key in seen:
            print(f"catalogo: voce scartata ({entry.key}: chiave ripetuta)", file=sys.stderr)
        else:
            seen.add(entry.key)
            entries.append(entry)
    return entries


# ---------------------------------------------------------------- cache HuggingFace


def hub_cache() -> Path:
    """La cache di HuggingFace, letta dall'ambiente (come fa huggingface_hub)."""
    for var in ("HF_HUB_CACHE", "HUGGINGFACE_HUB_CACHE"):
        if os.environ.get(var):
            return Path(os.environ[var])
    if os.environ.get("HF_HOME"):
        return Path(os.environ["HF_HOME"]) / "hub"
    return Path.home() / ".cache" / "huggingface" / "hub"


def inside(root: Path, path: Path) -> Path:
    """`path` se, una volta risolto, sta dentro `root`; altrimenti ValueError. Difesa in
    profondita': i nomi del catalogo sono gia' validati, ma un percorso che esce dalla sua
    radice farebbe cancellare o caricare file altrui."""
    root_r = root.resolve()
    path_r = path.resolve()
    if path_r == root_r or root_r not in path_r.parents:
        raise ValueError(f"percorso fuori da {root}: {path}")
    return path


def repo_dir(repo: str) -> Path:
    if not _REPO.fullmatch(repo) or ".." in repo:
        raise ValueError(f"repository non valido: {repo!r}")
    cache = hub_cache()
    path = inside(cache, cache / f"models--{repo.replace('/', '--')}")
    if path.resolve().parent != cache.resolve():
        raise ValueError(f"repository non valido: {repo!r}")
    return path


def snapshot_dir(entry: Entry) -> Path:
    if not _REVISION.fullmatch(entry.revision):
        raise ValueError(f"revisione non valida: {entry.revision!r}")
    return repo_dir(entry.repo) / "snapshots" / entry.revision


def _required_files(entry: Entry, snap: Path) -> list[Path] | None:
    """I file che devono esserci perche' la revisione sia usabile, o None se non si sa dire
    (config.json illeggibile). Un download interrotto lascia nella cartella solo una parte dei
    file: guardare il peso non basta, i `.py` del modello possono mancare."""
    if entry.loader in _FIXED_FILES:
        return [snap / f for f in _FIXED_FILES[entry.loader]]
    if entry.loader == "transformers_seg":
        required = [snap / "config.json", snap / "model.safetensors"]
        try:
            cfg = json.loads((snap / "config.json").read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return None if (snap / "config.json").exists() else required
        for target in (cfg.get("auto_map") or {}).values():
            if isinstance(target, str) and "." in target:
                required.append(snap / (target.split(".")[0] + ".py"))
        return required
    return None


def is_installed(entry: Entry) -> bool:
    """La revisione del catalogo e' completa nella cache? Si guarda il disco, senza importare
    huggingface_hub (che legge HF_HUB_OFFLINE una sola volta, all'import)."""
    snap = snapshot_dir(entry)
    if not snap.is_dir():
        return False
    required = _required_files(entry, snap)
    return required is not None and all(p.exists() for p in required)


def installed_size(entry: Entry) -> int:
    """Byte dei file della revisione (seguendo i collegamenti), 0 se non c'e'."""
    snap = snapshot_dir(entry)
    if not snap.is_dir():
        return 0
    total = 0
    for p in snap.rglob("*"):
        try:
            if p.is_file():
                total += p.stat().st_size
        except OSError:
            pass
    return total
