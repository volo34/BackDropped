# onnxruntime CPU nel motore — misurato su PC A

2026-11-30, PC A (i7-10750H 6c/12t, 32 GB), onnxruntime-directml 1.24.4
(provider CPU), export fp32 di `export_onnx.py` (2026-10-09). Script: `onnx_mem.py`,
`time_batch.py --backend`. Dati: `onnx_mem_birefnet_hr_matting.json`,
`batch_timing_normale_n3_{onnx,torch}.json` (tempi), `batch_timing_normale_n1_{onnx,torch}.json`
(tempi e RAM: nel giro da 3 il campionatore leggeva il lanciatore del venv e non
l'interprete, ed è stato corretto).

## Perché

Decisione del 2026-10-10: senza CUDA, onnxruntime CPU fp32 (STATO.md §1). Era misurato
esatto e 2,4× PyTorch CPU sul `lite`, e 28,1 s per `hr_matting` sulla CPU della
macchina con la 3060. Su PC A `hr_matting` non era mai stato misurato: la prova si era
fermata con la schermata blu della P620.

## La RAM: con i default onnxruntime non ci sta

Una sola inferenza di `hr_matting` a 2048, fp32, su `ppm_00`:

| opzioni di sessione | sessione | inferenza | picco privato | alpha vs PyTorch (max) |
|---|---|---|---|---|
| default (arena, pattern, `ENABLE_ALL`) | — | — | **> 29 GB, interrotto** | — |
| arena spenta | 14,2 s | **52,4 s** | **15,9 GB** | 4,4·10⁻⁵ |
| pattern spento, arena accesa | — | — | > 29 GB, interrotto | — |
| arena e pattern spenti | 14,6 s | 54,0 s | 15,9 GB | 4,4·10⁻⁵ |
| arena e pattern spenti, `ENABLE_BASIC` | 9,7 s | 58,7 s | 16,3 GB | 4,4·10⁻⁵ |

- **L'arena dell'allocatore CPU è tutto il problema.** Trattiene i buffer intermedi
  invece di restituirli, e questo grafo ne ha di enormi (la `deform_conv2d` riscritta
  con `Gather` + `MatMul`, a 2048; su DirectML lo stesso grafo occupava 9,9 GB di VRAM).
  Spenta, il picco si dimezza senza costare tempo.
- Il pattern di memoria non cambia niente; `ENABLE_BASIC` crea la sessione prima ma
  inferisce più lento e non risparmia RAM.
- Il caso di default è stato fermato da `RamGuard` con 1,9 GB liberi su 32: non è
  stato rilanciato. Le misure girano in un processo ciascuna, perché la memoria di
  onnxruntime non torna al sistema dentro lo stesso processo.

**Nel registro**: `enable_cpu_mem_arena = False`, `ENABLE_ALL`.

## Il lotto intero: ONNX contro PyTorch, entrambi su CPU

`time_batch.py --preset normale --n 3`, le prime 3 foto di PPM-100:

| | processo intero | avvio (model_ready) | caricamento modello | inferenza per foto |
|---|---|---|---|---|
| **onnx** | **190,0 s** | 15,8 s | 15,5 s | 50,5–55,6 s |
| torch | 417,9 s | 40,6 s | 38,5 s | 120,8–121,5 s |

**2,2× sul lotto, 2,3× sull'inferenza.** Gli altri stadi sono uguali, com'è giusto: sono
gli stessi. Il caricamento di PyTorch (38,5 s) qui era a cache del disco fredda, dopo il
giro ONNX.

Una foto, con il picco di memoria privata di tutto l'albero dei processi:

| | processo intero | avvio (model_ready) | foto | picco privato |
|---|---|---|---|---|
| **onnx** | **80,1 s** | 15,7 s | 64,0 s | **16,0 GB** |
| torch | 139,0 s | 8,9 s | 129,1 s | 13,4 GB |

A cache calda **l'avvio di PyTorch è più breve** (6,8 s di modello contro 15,4 s di
sessione onnxruntime): ONNX vince sull'inferenza, non sull'avvio. Il picco del lotto è
quello dell'inferenza (15,9 GB da sola): la pipeline non lo alza.

## Esattezza

- All'uscita del modello: scarto massimo **4,4·10⁻⁵** su `hr_matting`, **7,9·10⁻⁵** sul
  `lite`; nessun pixel oltre 10⁻³.
- Dopo la pipeline (`none`), sul `lite`: 1 pixel su 1,7 milioni scarta di 0,012. Non è
  il backend: fuori dalla banda `refine_alpha` forza l'alpha a 0 o 1 con una soglia
  sull'alpha grezzo, e un pixel a cavallo scatta da una parte o dall'altra. Il test
  (`test_engine.py`, gruppo 7) lo tollera esplicitamente: al più lo 0,01% dei pixel
  oltre 1/255, e scarto medio sui bordi sotto 10⁻⁴ (misurato: 1,3·10⁻⁶).

## Come si usa

- Gli export stanno in `%LOCALAPPDATA%\removebg\onnx\` oppure in `REMOVEBG_ONNX_DIR`.
  `python export_onnx.py export --model X` li produce in `cache/onnx/`,
  `python export_onnx.py install --model X` li copia dove il motore li cerca.
- `python -m removebg --backend auto|torch|onnx`. `auto`: PyTorch con CUDA; senza,
  onnxruntime se l'export del modello c'è, altrimenti PyTorch CPU. L'evento `start`
  riporta `backend` e `backend_reason`.

## Aperto

- **15,9 GB restano tanti.** PyTorch ne usa 12,4. Un PC da 16 GB non regge nessuno dei
  due percorsi a 2048; per scendere ancora bisogna guardare dentro il grafo (quale nodo
  fa il picco: probabilmente la `deform_conv2d` riscritta, che onnxruntime srotola e
  ordina a modo suo).
- **14–15 s per creare la sessione**, il doppio del caricamento PyTorch a cache calda,
  quasi tutto ottimizzazione del grafo. Si può salvare
  il grafo ottimizzato una volta per macchina (`optimized_model_filepath`) e ricaricarlo
  senza ottimizzare; con `ENABLE_ALL` il risultato dipende dall'hardware, quindi va
  prodotto sulla macchina stessa, al primo avvio.
- **Il motore importa ancora torch** per sapere se c'è CUDA (`pick_device`), anche
  quando poi usa onnxruntime. Su una macchina senza CUDA è avvio sprecato, e torch è
  la dipendenza più pesante da installare.
