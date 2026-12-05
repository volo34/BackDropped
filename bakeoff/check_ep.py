"""Verifica che un execution provider di onnxruntime sia DAVVERO utilizzabile.

Perche' serve uno script apposta: `ort.get_available_providers()` elenca i provider
COMPILATI nel pacchetto, non quelli istanziabili su questa macchina. onnxruntime
accetta un provider che non riesce a creare e ricade sulla CPU **in silenzio**.

Caso reale: onnxruntime-gpu 1.28 dichiara CUDAExecutionProvider, ma la sua DLL
cerca cublasLt64_13.dll (CUDA 13). Con torch cu126 quel file non c'e', la sessione
viene creata comunque, e gira su CPU. Un benchmark che si fida della lista riporta
"CUDA: 7.42s OK" mentre sta misurando la CPU.

L'unico controllo valido e' creare una sessione e rileggere quale provider e'
attivo.

    python check_ep.py CUDAExecutionProvider
    exit 0 = attivo davvero, 1 = non utilizzabile, 2 = errore d'ambiente
"""

from __future__ import annotations

import sys


def main() -> int:
    if len(sys.argv) < 2:
        print("uso: python check_ep.py <NomeExecutionProvider>", file=sys.stderr)
        return 2
    wanted = sys.argv[1]

    try:
        import onnxruntime as ort
    except ImportError as exc:
        print(f"onnxruntime non importabile: {exc}", file=sys.stderr)
        return 2

    compiled = list(ort.get_available_providers())
    print(f"provider compilati nel pacchetto: {compiled}")
    if wanted not in compiled:
        print(f"{wanted}: NON compilato nel pacchetto installato")
        return 1

    # Serve un modello vero per creare una sessione. Si usa l'export ONNX piu'
    # piccolo che il progetto scarica comunque, quindi in genere e' gia' in cache.
    try:
        from huggingface_hub import hf_hub_download

        path = hf_hub_download(
            "onnx-community/BiRefNet_lite-ONNX", "onnx/model.onnx",
            revision="de15b22ba131738a16dff04aab8bdf8dc32e3ac1")
    except Exception as exc:  # noqa: BLE001
        print(f"modello di prova non disponibile: {exc}", file=sys.stderr)
        return 2

    opts = ort.SessionOptions()
    opts.log_severity_level = 3
    try:
        sess = ort.InferenceSession(path, opts, providers=[wanted])
    except Exception as exc:  # noqa: BLE001
        print(f"{wanted}: creazione della sessione fallita: {type(exc).__name__}: {exc}")
        return 1

    active = list(sess.get_providers())
    print(f"provider attivi nella sessione: {active}")
    if active and active[0] == wanted:
        print(f"{wanted}: ATTIVO davvero")
        return 0

    print(
        f"{wanted}: RICADUTA SILENZIOSA -- richiesto {wanted}, attivo {active[0] if active else 'nessuno'}.\n"
        f"Il provider e' compilato ma non istanziabile qui: mancano o non combaciano\n"
        f"le dipendenze native (CUDA runtime, cuDNN, MSVC redistributable)."
    )
    return 1


if __name__ == "__main__":
    sys.exit(main())
