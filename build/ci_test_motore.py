"""Gruppi di bakeoff/test_engine.py che non hanno bisogno di modelli ne' di foto (CI).

In CI non ci sono i pesi dei modelli (GB) ne' le foto di prova (non versionate): si lanciano
solo i gruppi sui messaggi, sul catalogo e sui comandi dei modelli (contro un finto Hub
locale), con il Python del runtime, come lo usera' l'app installata.

    cd bakeoff
    ..\\build\\out\\pacchetto\\runtime\\python\\python.exe ..\\build\\ci_test_motore.py
"""
from __future__ import annotations

import sys
import tempfile
import traceback
from pathlib import Path

BAKEOFF = Path(__file__).resolve().parent.parent / "bakeoff"
sys.path.insert(0, str(BAKEOFF))

import test_engine as t  # noqa: E402

# Escluso test_catalogo_incluso_rotto: rompe il catalogo di una copia del pacchetto passata con
# PYTHONPATH, che il Python del runtime ignora per costruzione (._pth); gira col venv in locale.
GRUPPI = (
    t.test_messages, t.test_lingua, t.test_catalogo, t.test_modelli_rimuovi, t.test_scarica,
    t.test_scarica_annulla, t.test_scarica_errori, t.test_revisioni_fissate,
    t.test_catalogo_percorsi, t.test_gestione_guasti,
    t.test_scarica_spazio, t.test_scarica_revisione, t.test_fatal_imprevisto, t.test_withoutbg_pigro,
    t.test_scrittura,
)


def main() -> int:
    esiti = []
    for fn in GRUPPI:
        with tempfile.TemporaryDirectory() as tmp:
            try:
                esiti.append(fn(Path(tmp)))
            except Exception:  # noqa: BLE001
                print(f"  [FAIL] eccezione in {fn.__name__}")
                traceback.print_exc()
                esiti.append(False)
        print()
    print("=" * 60)
    print(f"{sum(esiti)}/{len(esiti)} gruppi senza modelli passati.")
    return 0 if all(esiti) else 1


if __name__ == "__main__":
    sys.exit(main())
