# RTX 2070: i numeri della GPU, e una mia conclusione da ritirare

Bundle da `PC B`: RTX 2070 8 GB **sm_75**, i7-7700 4c/8t, 32 GB RAM,
Windows 10, **Python 3.14.2**, torch **2.13.0+cu126**, `cuda_available: True`,
device `cuda` in **fp16**. Stesso codice, stessi pesi, stesse foto di PC A.

Rianalizzabile con `python analyze_bundle.py incoming\PC_B .`

## 1. La GPU cambia tutto: 87x sull'inferenza

| modello | inferenza PC A (CPU) | inferenza 2070 (CUDA fp16) | rapporto |
|---|---|---|---|
| `birefnet_hr_matting` | 140,5 s | **1,61 s** | **87x** |
| `birefnet_hr` | 135,7 s | 1,46 s | 93x |
| `birefnet_matting` | 26,8 s | 0,60 s | 45x |
| `rmbg2` | 27,7 s | 0,58 s | 48x |
| `birefnet_lite` | 16,9 s | 0,37 s | 46x |
| `ben2` | 13,5 s | 0,83 s | 16x |

E il picco di RAM per `birefnet_hr_matting` scende da **12,4 GB a 4,1 GB**, perche'
il lavoro passa in VRAM. Il vincolo "un PC da 16 GB non lo regge" vale solo per il
percorso CPU.

Conseguenza sul prodotto: **con una GPU il modello migliore diventa il default**,
non piu' il preset "massima qualita'". 3,71 s totali per foto sono accettabili in
un menu contestuale; 143 s no.

## 2. fp16 non costa nulla in qualita': verificato, non assunto

Stessa qualita' fino alla quarta cifra decimale, su tutte e 18 le combinazioni:

| combinazione | PC A (CPU fp32) | 2070 (CUDA fp16) |
|---|---|---|
| `birefnet_hr_matting` / `none` | 0,0506 | 0,0507 |
| `birefnet_matting` / `none` | 0,0649 | 0,0649 |
| `rmbg2` / `none` | 0,0823 | 0,0823 |
| `ben2` / `none` | 0,1141 | 0,1140 |
| `birefnet_lite` / `none` | 0,0810 | 0,0810 |

Divergenza massima su tutte le combinazioni: **0,0005**. La precisione dimezzata si
puo' usare senza riserve, e serve: e' quella che fa entrare i modelli in VRAM.

Vale anche come controllo di integrita' del pacchetto: due macchine diverse, Python
diversi (3.12 e 3.14), torch diversi (CPU e cu126), stessi risultati.

## 3. Il collo di bottiglia si e' spostato: ora e' la mia pipeline, non il modello

A piena risoluzione (3 foto, 14,5 MP medi) sulla 2070:

| configurazione | inferenza | refine | fg-est | TOTALE |
|---|---|---|---|---|
| `birefnet_hr_matting` + `none` | 1,39 s | 1,08 s | 2,80 s | 5,27 s |
| `birefnet_hr_matting` + `cf` | 1,39 s | **14,13 s** | 2,80 s | **18,34 s** |
| `birefnet_matting` + `none` | 0,64 s | 0,67 s | 3,03 s | 4,35 s |
| `birefnet_matting` + `cf` | 0,64 s | **23,12 s** | 2,77 s | **26,53 s** |

Con `cf`, il modello e' il **2,4%** del tempo totale. Il raffinamento costa **36x**
l'inferenza. Anche senza `cf`, la foreground estimation (2,8 s) costa il doppio del
modello.

Su CPU questo era invisibile: l'inferenza dominava e il resto sembrava rumore. Su
una macchina GPU il costo del raffinamento **passa da nota a piede di pagina a
problema numero uno**, ed e' l'unica cosa che vale ottimizzare.

> ⚠️ **CORREZIONE.** Qui avevo scritto che la causa fosse `estimate_alpha_cf` che
> costruisce il Laplaciano su tutti i pixel della finestra invece che sui soli
> incerti. **È falso**: pymatting fa già la riduzione `L_U = L[is_unknown, :][:,
> is_unknown]` e `cf_laplacian` accetta `is_known` per limitare il lavoro. La causa
> reale non è ancora stata determinata: va profilata. Vedi [`STATO.md`](STATO.md).

## 4. Una mia conclusione da ritirare: "il backend di produzione deve essere ONNX"

Dal benchmark eseguito sulla 2070:

```
provider disponibili: ['DmlExecutionProvider', 'CPUExecutionProvider']
torch / cpu / fp32     13.71s   1.0x
onnx / cpu / fp32       7.52s   1.8x   <-- dichiarato "migliore"
onnx / cpu / fp16       8.32s   1.6x
onnx / dml / fp32        n/d           RUNTIME_EXCEPTION
onnx / dml / fp16       8.40s   1.6x
```

Il benchmark ha dichiarato vincitore ONNX su CPU a 7,52 s. **Ma nello stesso run,
PyTorch su CUDA fp16 faceva 1,61 s** -- cinque volte piu' veloce del "vincitore".

Il confronto era viziato da due errori miei:

1. **`RUN.ps1` installava `onnxruntime-directml` anche sulla macchina CUDA.**
   `onnxruntime-directml` e `onnxruntime-gpu` si escludono (forniscono entrambi il
   pacchetto `onnxruntime`) e portano execution provider diversi: DirectML+CPU il
   primo, **CUDA+TensorRT+CPU** il secondo. Quindi l'EP CUDA non era nemmeno
   installato, e il benchmark ha misurato la sua assenza credendo di misurare una
   prestazione.
2. **`bench_onnx.py` usava PyTorch su CPU come unico baseline**, anche su una
   macchina con CUDA disponibile. Confrontare ONNX con torch-su-CPU su una macchina
   GPU non dice niente.

Quindi la conclusione di `BACKEND-BENCHMARK.md` -- "il backend di produzione deve
essere ONNX Runtime" -- **resta valida per le macchine senza CUDA** (dove ONNX+DirectML
fp16 e' 2,9-3,4x PyTorch CPU) ed e' **non dimostrata per le macchine CUDA**, dove
PyTorch+CUDA batte tutto quello che abbiamo misurato finora.

La domanda aperta e': ONNX con **CUDAExecutionProvider** (o TensorRT) batte
PyTorch+CUDA? Non lo sappiamo, perche' non l'abbiamo mai eseguito.

Correzioni applicate:
- `RUN.ps1` ora installa `onnxruntime-gpu` quando torch e' stato installato con
  CUDA, verifica che `CUDAExecutionProvider` compaia davvero, e ripiega su DirectML
  solo se non compare.
- `bench_onnx.py` rileva da se' i provider disponibili (`--providers auto`),
  avvisa a schermo se l'EP CUDA e' assente, e misura PyTorch su **tutte** le
  configurazioni possibili (cpu fp32, cuda fp16, cuda fp32) invece che solo su CPU.

## 5. DirectML fp32 fallisce anche con 8 GB

`RUNTIME_EXCEPTION` su DirectML fp32 sia sulla P620 (4 GB) sia sulla 2070 (8 GB).
Non e' quindi un limite di VRAM come avevo supposto per la P620: e' un problema di
DirectML con questo grafo in fp32. In fp16 funziona su entrambe. Per il selettore:
su DirectML **fp16 non e' una preferenza, e' l'unica opzione che funziona**.

## 6. La classifica dei modelli non cambia

Identica a PC A, come deve essere: `birefnet_hr_matting` primo (0,0507), poi
`birefnet_hr` e `birefnet_matting` a pari merito (0,0649), poi `birefnet_lite`
(0,0810) e `rmbg2` (0,0823), ultimo `ben2` (0,1140).

Con i tempi della GPU pero' cambia il **rapporto qualita'/prezzo**:
`birefnet_hr_matting` costa 3,71 s contro i 2,18 s di `birefnet_matting`, cioe'
+70% di tempo per -22% di errore. Su CPU lo stesso salto costava +400%.
