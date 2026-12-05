# Backend: la domanda aperta ha una risposta

Terzo bundle da PC B, con `onnxruntime-gpu` 1.28 installato e
`CUDAExecutionProvider` presente. Benchmark su BiRefNet_lite @1024, foto 1800x1200:

| configurazione | steady | vs torch CPU |
|---|---|---|
| torch / cpu / fp32 | 13,64 s | 1,0x |
| **torch / cuda / fp16** | **0,13 s** | **101,7x** |
| torch / cuda / fp32 | 0,20 s | 67,9x |
| onnx / cpu / fp32 | 7,44 s | 1,8x |
| onnx / cpu / fp16 | 8,46 s | 1,6x |
| onnx / cuda / fp32 | 7,42 s | 1,8x |
| onnx / cuda / fp16 | 8,40 s | 1,6x |

## Le righe "onnx / cuda" sono false

7,42 s contro i 7,44 s di `onnx / cpu / fp32`: identici. Perche' l'EP CUDA **non era
istanziabile** e onnxruntime e' ricaduto sulla CPU in silenzio:

```
Error loading "onnxruntime\capi\onnxruntime_providers_cuda.dll"
which depends on "cublasLt64_13.dll" which is missing.
Failed to create CUDAExecutionProvider. Require cuDNN 9.* and CUDA 13.*
```

Causa: **`onnxruntime-gpu` >= 1.27 e' compilato per CUDA 13**, mentre torch `cu126`
porta CUDA 12. Per CUDA 12 serve `onnxruntime-gpu <= 1.26` (build CUDA 12.8,
compatibile con ogni 12.x).

## L'errore di verifica che ho commesso, e come e' corretto

`RUN.ps1` verificava l'execution provider leggendo `get_available_providers()`. **Quella
lista elenca i provider COMPILATI nel pacchetto, non quelli istanziabili su questa
macchina.** Il mio controllo e' passato, il provider non funzionava, e il benchmark ha
riportato `onnx / cuda / fp32 -> 7.42s OK` mentre misurava la CPU.

E' esattamente la classe di degrado silenzioso che dicevo di voler evitare, e mi ha
colpito. Una misura che mente e' peggio di una misura mancante.

Correzioni:

- **`check_ep.py`** (nuovo): crea una sessione vera e rilegge `sess.get_providers()`.
  E' l'unico controllo valido. Verificato in entrambi i versi sulla P620: DirectML
  "ATTIVO davvero" (exit 0), CUDA "NON compilato" (exit 1).
- **`bench_onnx.py`**: dopo aver creato la sessione confronta il provider richiesto
  con quello attivo, e se non combaciano riporta `RICADUTA SILENZIOSA` invece di un
  tempo. Nessun numero al posto di un numero sbagliato.
- **`RUN.ps1`**: la versione di `onnxruntime-gpu` si scegle dalla major di CUDA di
  torch (`torch.version.cuda`) -- `<=1.26` per CUDA 12, ultima per CUDA 13 -- e la
  verifica passa da `check_ep.py`. Se l'EP CUDA non e' utilizzabile ripiega su
  DirectML invece di restare senza provider GPU.

## Il verdetto, che non cambia anche sistemando l'EP CUDA

**PyTorch CUDA fp16 fa 0,13 s.** Il miglior ONNX misurato ne fa 7,42. Sono **57x**.
Anche ammettendo che l'EP CUDA funzionante fosse due volte piu' veloce del meglio
che abbiamo visto, si passerebbe da 0,13 s a qualche centesimo -- su una pipeline
dove il raffinamento costa **14-23 s**.

Quindi:

| macchina | backend | motivo |
|---|---|---|
| con CUDA | **PyTorch CUDA fp16** | 101x sulla CPU, e fp16 non costa qualita' (verificato: divergenza max 0,0005) |
| senza CUDA | **ONNX + DirectML fp16** | 2,9-3,4x su PyTorch CPU; su DirectML fp32 va in errore, fp16 e' l'unica opzione |

**Su una macchina con GPU l'inferenza del modello e' praticamente gratis** (0,13 s su
un totale di 18-26 s). Inseguire ONNX su CUDA sarebbe ottimizzare lo 0,7% del tempo.
L'intero budget di ottimizzazione appartiene alla pipeline CPU-side: il closed-form
matting (14-23 s) e la foreground estimation (2,8 s).

Questo chiude la questione del backend e la riapre in un punto solo: `cf`.
