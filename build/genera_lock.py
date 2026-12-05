"""Rigenera cpu-requirements.lock e gpu-requirements.lock (Fase 5).

I lock si aggiornano DI PROPOSITO, non a ogni build: questo script si lancia a mano quando
si cambia una versione in requisiti-cpu.in / requisiti-gpu.in / vincoli.txt, e il diff dei
lock si rilegge prima del commit.

Come funziona: pip risolve le dipendenze per il Python del runtime (3.13, x64, Windows)
anche se lo script gira con un altro Python (`--python-version`, `--platform`,
`--only-binary=:all:`), in modalita' `--dry-run --report`: non scarica le ruote (le
legge dai metadati PEP 658 degli indici), scrive cosa installerebbe con URL e sha256.

    python -I build\\genera_lock.py            # rigenera entrambi i lock
    python -I build\\genera_lock.py --controlla  # esce con 1 se i lock non sono aggiornati

Il lock GPU contiene solo cio' che manca o cambia rispetto al lock CPU (torch e
torchvision cu126 ed eventuali dipendenze nuove): l'app lo installa con
`pip install --no-deps --require-hashes --target runtime\\gpu.tmp`, e runtime\\gpu viene
prima di runtime\\cpu nel ._pth.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import subprocess
import sys
import tempfile
import urllib.request
from pathlib import Path

QUI = Path(__file__).resolve().parent

# Il Python del runtime (deve coincidere con python-embed.json).
PY_VERSION = "3.13"
PY_ABI = "cp313"
PLATFORM = "win_amd64"

PYPI = "https://pypi.org/simple"
TORCH_CPU = "https://download.pytorch.org/whl/cpu"
TORCH_CU126 = "https://download.pytorch.org/whl/cu126"

TESTATA = """\
# {nome}: GENERATO da build/genera_lock.py, non modificarlo a mano.
# Fonte: build/{fonte} (+ build/vincoli.txt). Python {py} x64 ({abi}, {plat}).
# Installazione: python -m pip install --require-hashes --no-deps --only-binary=:all:
#                --target <cartella> -r {nome}
"""


def norm(nome: str) -> str:
    return re.sub(r"[-_.]+", "-", nome).lower()


def risolvi(req_in: Path, indici: list[str], vincoli: Path | None) -> list[dict]:
    """Chiede a pip cosa installerebbe per Python 3.13 win_amd64. Restituisce le voci del report."""
    with tempfile.TemporaryDirectory(prefix="rb-lock-") as tmp:
        report = Path(tmp) / "report.json"
        cmd = [sys.executable, "-m", "pip", "install", "--dry-run", "--ignore-installed",
               "--quiet", "--disable-pip-version-check", "--no-cache-dir",
               "--report", str(report), "--target", str(Path(tmp) / "t"),
               "--only-binary=:all:", "--python-version", PY_VERSION,
               "--implementation", "cp", "--abi", PY_ABI, "--platform", PLATFORM,
               "--index-url", indici[0]]
        for extra in indici[1:]:
            cmd += ["--extra-index-url", extra]
        if vincoli is not None:
            cmd += ["-c", str(vincoli)]
        cmd += ["-r", str(req_in)]
        subprocess.run(cmd, check=True)
        dati = json.loads(report.read_text(encoding="utf-8"))
    return dati["install"]


def sha256_di(voce: dict) -> str:
    info = voce["download_info"]
    hashes = info.get("archive_info", {}).get("hashes", {})
    if "sha256" in hashes:
        return hashes["sha256"]
    h = info.get("archive_info", {}).get("hash", "")
    if h.startswith("sha256="):
        return h.split("=", 1)[1]
    # L'indice non pubblica l'hash: si scarica e si calcola (in memoria a blocchi).
    url = info["url"]
    print(f"  (nessun hash nell'indice, calcolo da {url})", file=sys.stderr)
    s = hashlib.sha256()
    with urllib.request.urlopen(url) as r:
        for blocco in iter(lambda: r.read(1 << 20), b""):
            s.update(blocco)
    return s.hexdigest()


def righe(voci: list[dict]) -> list[str]:
    out = []
    for v in sorted(voci, key=lambda v: norm(v["metadata"]["name"])):
        nome = norm(v["metadata"]["name"])
        ver = v["metadata"]["version"]
        url = v["download_info"]["url"]
        file = url.rsplit("/", 1)[-1].split("#", 1)[0]
        if not (file.endswith(".whl") and (PY_ABI in file or "abi3" in file or "none-any" in file)):
            raise SystemExit(f"ERRORE: {nome} {ver}: non e' una ruota per {PY_ABI}/{PLATFORM}: {file}")
        out.append(f"{nome}=={ver} \\\n    --hash=sha256:{sha256_di(v)}\n    # {file}")
    return out


def scrivi(nome: str, fonte: str, indici: list[str], corpo: list[str]) -> str:
    testo = TESTATA.format(nome=nome, fonte=fonte, py=PY_VERSION, abi=PY_ABI, plat=PLATFORM)
    testo += f"--index-url {indici[0]}\n"
    for extra in indici[1:]:
        testo += f"--extra-index-url {extra}\n"
    testo += "\n" + "\n".join(corpo) + "\n"
    return testo


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--controlla", action="store_true",
                    help="non scrive: esce con 1 se i lock su disco sono diversi da quelli rigenerati")
    args = ap.parse_args()

    vincoli = QUI / "vincoli.txt"
    print("Risolvo il runtime CPU...", file=sys.stderr)
    cpu = risolvi(QUI / "requisiti-cpu.in", [PYPI, TORCH_CPU], vincoli)
    cpu_ver = {norm(v["metadata"]["name"]): v["metadata"]["version"] for v in cpu}
    for obbligatorio in ("pip", "torch", "onnxruntime"):
        if obbligatorio not in cpu_ver:
            raise SystemExit(f"ERRORE: {obbligatorio} manca dal lock CPU")
    if "onnxruntime-directml" in cpu_ver or "onnxruntime-gpu" in cpu_ver:
        raise SystemExit("ERRORE: il runtime CPU deve avere onnxruntime puro")

    print("Risolvo il supporto NVIDIA (cu126)...", file=sys.stderr)
    # Le dipendenze comuni (numpy, pillow, sympy, ...) alle stesse versioni del lock CPU: il
    # lock GPU non deve portarne di diverse, che finirebbero prima di cpu\ nel sys.path.
    with tempfile.TemporaryDirectory(prefix="rb-vincoli-") as tmp:
        vincoli_gpu = Path(tmp) / "vincoli-gpu.txt"
        vincoli_gpu.write_text("".join(f"{n}=={v}\n" for n, v in cpu_ver.items()
                                       if n not in ("torch", "torchvision")), encoding="utf-8")
        gpu_tutto = risolvi(QUI / "requisiti-gpu.in", [TORCH_CU126, PYPI], vincoli_gpu)
    # Solo cio' che manca o cambia rispetto alla CPU: il resto lo da' gia' runtime\cpu.
    gpu = [v for v in gpu_tutto
           if cpu_ver.get(norm(v["metadata"]["name"])) != v["metadata"]["version"]]
    torch_cpu = cpu_ver["torch"].split("+")[0]
    torch_gpu = next((v["metadata"]["version"] for v in gpu if norm(v["metadata"]["name"]) == "torch"), "")
    if torch_gpu.split("+")[0] != torch_cpu or not torch_gpu.endswith("+cu126"):
        raise SystemExit(f"ERRORE: torch GPU {torch_gpu!r} non e' la stessa versione di torch CPU {torch_cpu!r} in cu126")
    nuovi = [norm(v["metadata"]["name"]) for v in gpu if norm(v["metadata"]["name"]) not in cpu_ver]
    gpu_indici = [TORCH_CU126] + ([PYPI] if nuovi else [])

    testi = {
        "cpu-requirements.lock": scrivi("cpu-requirements.lock", "requisiti-cpu.in", [PYPI, TORCH_CPU], righe(cpu)),
        "gpu-requirements.lock": scrivi("gpu-requirements.lock", "requisiti-gpu.in", gpu_indici, righe(gpu)),
    }
    diversi = []
    for nome, testo in testi.items():
        dest = QUI / nome
        vecchio = dest.read_text(encoding="utf-8") if dest.exists() else None
        if vecchio != testo:
            diversi.append(nome)
            if not args.controlla:
                dest.write_text(testo, encoding="utf-8", newline="\n")
    print(f"CPU: {len(cpu)} pacchetti; GPU: {len(gpu)} (nuovi rispetto alla CPU: {nuovi or 'nessuno'})", file=sys.stderr)
    if args.controlla:
        if diversi:
            print("Lock non aggiornati: " + ", ".join(diversi), file=sys.stderr)
            return 1
        print("Lock aggiornati.", file=sys.stderr)
    else:
        print("Scritti: " + (", ".join(diversi) or "nessuna modifica"), file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main())
