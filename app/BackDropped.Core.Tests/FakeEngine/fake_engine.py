"""Motore finto per i test di EngineRunner: stessi eventi e stessi nomi di campo del vero
(removebg/__main__.py), ma senza modello e solo con la libreria standard.

Uso: fake_engine.py <scenario> --preset P --files-from F
Scenari: ok, slow (0,5 s per stadio), hold (il primo file resta in lavorazione finche' non arriva un
comando, skip o cancel), fatal, crash, garbage.

Gestione dei modelli (Fase 2e): fake_engine.py <scenario> modelli|scarica <k>|rimuovi <k> [--catalogo P]
Scenari: ok (modelli: hr e matting scaricati, lite e ben2 no; scarica in 4 passi da 0,1 s),
slow (scarica in 40 passi da 0,1 s), hold (dopo il primo passo aspetta cancel), fatal, crash, old (motore senza i comandi: argparse, uscita 2).
"""
import json
import os
import sys
import threading
import time

STAGES = ["load", "inference", "refine", "foreground", "save"]

cancel_all = False
skipped = set()


def emit(**event):
    print(json.dumps(event), flush=True)


def read_commands():
    # Come il motore vero: stdin chiuso vale come annullamento del lotto.
    global cancel_all
    for line in sys.stdin:
        line = line.rstrip("\r\n")
        if line == "cancel":
            cancel_all = True
        elif line.startswith("skip "):
            skipped.add(int(line[5:]))
    cancel_all = True


def wait_for_command(limit_s=120):
    # Per "hold": niente finestre a tempo nei test, il motore aspetta il comando. Il limite evita solo
    # un processo appeso per sempre se il test fallisce prima di mandarlo.
    end = time.time() + limit_s
    while not cancel_all and not skipped and time.time() < end:
        time.sleep(0.02)


def manage(scenario, command, rest):
    print("fake engine: argv " + " ".join(sys.argv[1:]), file=sys.stderr, flush=True)
    if scenario == "old":
        print("usage: removebg [-h] --preset ...", file=sys.stderr, flush=True)
        print("removebg: error: unrecognized arguments", file=sys.stderr, flush=True)
        return 2
    threading.Thread(target=read_commands, daemon=True).start()
    if scenario == "fatal":
        emit(event="fatal", message="Impossibile scaricare: nessuna connessione a internet.")
        return 2
    if scenario == "crash":
        return 3
    if command == "modelli":
        state = {"birefnet_hr_matting": 445_000_000, "birefnet_matting": 885_000_000,
                 "birefnet_lite": 0, "ben2": 0}
        for key, size in state.items():
            emit(event="model", key=key, installed=size > 0, size_bytes=size, revision="0" * 40)
        emit(event="done")
        return 0
    key = rest[0]
    if command == "rimuovi":
        emit(event="removed", key=key, freed_bytes=123)
        emit(event="done")
        return 0
    steps = 40 if scenario == "slow" else 4
    total = 4_000_000
    emit(event="download_start", key=key, total_bytes=total)
    for i in range(1, steps + 1):
        time.sleep(0.1)
        if cancel_all:
            emit(event="download_cancelled", key=key)
            return 1
        emit(event="download_progress", key=key, done_bytes=total * i // steps, total_bytes=total)
        if scenario == "hold" and i == 1:
            wait_for_command()
    emit(event="download_done", key=key, size_bytes=total, already_present=scenario == "present")
    return 0


def main():
    scenario = sys.argv[1]
    if len(sys.argv) > 2 and sys.argv[2] in ("modelli", "scarica", "rimuovi"):
        return manage(scenario, sys.argv[2], sys.argv[3:])
    preset = sys.argv[sys.argv.index("--preset") + 1]
    list_path = sys.argv[sys.argv.index("--files-from") + 1]
    with open(list_path, encoding="utf-8-sig") as f:
        files = [line.strip() for line in f if line.strip()]

    print("fake engine: avvio", file=sys.stderr, flush=True)
    print("fake engine: argv " + " ".join(sys.argv[1:]), file=sys.stderr, flush=True)
    print(f"fake engine: cartella di lavoro {os.getcwd()}", file=sys.stderr, flush=True)
    threading.Thread(target=read_commands, daemon=True).start()

    emit(event="start", files=len(files), preset=preset, model="fake", refine=False,
         device="cpu", device_reason="test", backend="fake", backend_reason="test",
         hf_offline=False)
    if scenario == "fatal":
        emit(event="fatal", message="lotto non avviabile")
        return 2
    emit(event="model_loading", model="fake")
    emit(event="model_ready", seconds=0.0, dtype="float32")

    delay = 0.5 if scenario == "slow" else 0.0
    ok = cancelled = 0
    t0 = time.time()
    for i, path in enumerate(files):
        if cancel_all or i in skipped:
            emit(event="file_cancelled", index=i, path=path)
            cancelled += 1
            continue
        emit(event="file_start", index=i, path=path)
        if scenario == "crash":
            return 3
        if scenario == "hold" and i == 0:
            wait_for_command()
        if scenario == "garbage" and i == 0:
            print('{"event":"progr', flush=True)
        stopped = False
        for stage in STAGES:
            time.sleep(delay)
            if cancel_all or i in skipped:
                stopped = True
                break
            emit(event="progress", index=i, stage=stage, fraction=1.0, eta_s=0.0)
        if stopped:
            emit(event="file_cancelled", index=i, path=path)
            cancelled += 1
            continue
        emit(event="file_done", index=i, path=path, output=path + "_cutout.png",
             seconds=delay * len(STAGES), stages={s: delay for s in STAGES})
        ok += 1
    emit(event="done", ok=ok, failed=0, cancelled=cancelled, seconds=time.time() - t0)
    return 0 if cancelled == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
