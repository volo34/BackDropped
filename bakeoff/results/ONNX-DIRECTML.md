# ONNX e DirectML: export fatto, verdetto rivisto

Misure del 2026-10-09 su **PC A** (PC A: i7-10750H, Quadro P620 4 GB, Intel UHD)
e del 2026-10-09 sera su **PC C** (RTX 3060 12 GB, driver 616.56, Python 3.11,
torch 2.14.1+cu126), con `export_onnx.py check` e `RUN.ps1 -Fase2`. File grezzi in
`incoming/PC_C/`. Riferimento di ogni confronto: i logit di PyTorch fp32 su CPU,
calcolati su PC A sulla stessa foto (`ppm_00`), quindi lo stesso numero su entrambe le
macchine.

## Il verdetto, in breve

**Deciso dall'utente il 2026-10-10: sulle macchine senza CUDA si usa onnxruntime CPU
fp32. DirectML è abbandonato.**

- **Sulle macchine senza CUDA il backend giusto è onnxruntime su CPU in fp32, non
  DirectML.** È esatto (scarto 0,00000 sull'alpha) e 2,4× più veloce di PyTorch CPU
  sul `lite` misurato su PC A.
- **`hr_matting` a 2048 su DirectML non sta in una GPU piccola**: 9,9 GB di VRAM di picco
  sulla 3060, sia in fp32 sia in fp16. Le macchine a cui DirectML era destinato (senza
  CUDA, quindi integrate o schede da 4 GB) non lo reggono. E in fp16 su DirectML il suo
  alpha è **sbagliato**.
- Questo rovescia una parte di `BACKEND-VERDICT.md` (agosto: «senza CUDA → ONNX + DirectML
  fp16»). Quel verdetto era misurato solo sul `lite`, con un export che oggi si è rivelato
  impreciso (vedi sotto), e su una P620 che va in throttling termico.

## `birefnet_lite` (1024²)

| macchina | backend | tempo | scarto medio sui bordi | max |
|---|---|---|---|---|
| PC A | PyTorch CPU fp32 | 16,6 s | riferimento | |
| PC A | onnxruntime CPU fp32 | **6,9 s** | 0,00000 | 0,00006 |
| PC A | onnxruntime CPU fp16 | 7,9 s | 0,00046 | 0,0059 |
| PC A | DirectML fp16, Intel UHD | 6,9 s | 0,004 | 0,088 |
| PC A | DirectML fp16, export onnx-community (P620 in throttling) | 128,8 s | 0,039 | 0,51 |
| 3060 | onnxruntime CPU fp32 | 2,95 s | 0,00000 | 0,0001 |
| 3060 | onnxruntime CPU fp16 | 3,45 s | 0,00046 | 0,0061 |
| 3060 | DirectML fp32 | 0,33 s | 0,00000 | 0,0001 |
| 3060 | DirectML fp16 | 0,21 s | 0,0013 | 0,0119 |

La maschera del soggetto (alpha > 0,5) è identica a PyTorch in tutte le righe tranne
quella di onnx-community: 34,57%.

## `birefnet_hr_matting` (2048²)

| macchina | backend | tempo | VRAM di picco | scarto medio sui bordi | max |
|---|---|---|---|---|---|
| PC A | PyTorch CPU fp32 | 138–142 s | | riferimento | |
| 3060 | onnxruntime CPU fp32 | **28,1 s** | | 0,00000 | 0,0000 |
| 3060 | onnxruntime CPU fp16 | 35,9 s | | 0,00013 | 0,0017 |
| 3060 | DirectML fp32 | 22,3 s | 9,9 GB | 0,00000 | 0,0000 |
| 3060 | **DirectML fp16** | 11,7 s | 9,9 GB | **0,257** | **1,0** |

PyTorch CPU sulla CPU della 3060 non è stato misurato. **Stima**, non misura: la CPU di
PC C (RTX 3060) fa il `lite` in onnxruntime 2,3× più veloce di PC A (6,9 / 2,95); se lo stesso
fattore vale per `hr_matting`, onnxruntime CPU su PC A farebbe ~66 s contro i 138 s di
PyTorch, cioè ~2,1×.

**Il fp16 di `hr_matting` è giusto su CPU (0,00013) e sbagliato su DirectML (0,257, con
la maschera del soggetto al 34,37% invece del 33,49%).** Il `lite` in fp16 su DirectML
invece è corretto. Ipotesi, non verificata: DirectML accumula i prodotti in fp16, e Swin-L
(canali e somme più grandi di Swin-T) supera la gamma o la precisione del fp16 dove la
CPU, che accumula in fp32, no. Non vale la pena inseguirla: `hr_matting` su DirectML non
entra comunque nelle GPU a cui DirectML era destinato.

Il picco di VRAM è quello letto da `nvidia-smi` per l'intera scheda (a riposo 1,0 GB),
e l'allocatore di DirectML può tenere memoria in più di quella strettamente necessaria:
è un limite superiore, non un fabbisogno esatto. Ma 9,9 GB contro i 4 GB di una P620 non
lascia margini di interpretazione.

## Come è fatto l'export (perché non è banale)

`export_onnx.py`:

1. **`deform_conv2d` riscritta.** Il decoder di BiRefNet (ASPPDeformable) usa
   `torchvision.ops.deform_conv2d`, che ONNX non ha. Il convertitore usato da
   onnx-community (`deform_conv2d_onnx_exporter`) è scritto per torch 2.0 e su 2.13 non
   funziona: prima non trova `JitScalarType`, poi trova le dimensioni dei tensori a
   `None`. La prima riscrittura con `grid_sample` era corretta ma DirectML non esegue
   `GridSample` (300 nodi su CPU, metà del grafo). Quella finale usa `Gather` + `MatMul`.
2. **Esatta in fp16.** La posizione di campionamento è base intera + offset; tenendo
   separate le due parti, la frazione bilineare dipende solo dall'offset (piccolo) e
   l'angolo è un intero esatto. Errore di posizione 0,004 px, contro 0,25 px della
   versione ingenua che è quella di onnx-community: da lì vengono i suoi 0,039.
   Identica a torchvision: 10⁻¹⁵ di differenza relativa in float64.
3. **Conversione fp16** con `onnxconverter-common`, dopo aver ripiegato l'aritmetica delle
   forme con l'ottimizzatore BASIC di onnxruntime (da 23.696 a 6.276 nodi sul `lite`), e
   correggendo i `Cast` verso float32 che il convertitore lascia con il tipo sbagliato.

## Lezioni

- **DirectML non esegue `GridSample`**, e si scopre solo vietando la ricaduta su CPU
  (`session.disable_cpu_ep_fallback`). Altrimenti onnxruntime sposta i nodi sulla CPU in
  silenzio e si misura un ibrido lento.
- **Un'uscita tutta a zero non è un risultato.** Sulla P620 in throttling DirectML ha
  restituito 1.048.576 logit su 1.048.576 a zero, senza errori. `check` ora la scarta.
- **Con due GPU, DirectML le numera a modo suo**: su PC A `device_id 0` è la Intel, `1`
  la P620; senza indicazione onnxruntime sceglie la P620.
- **Il crash di PC A** (STATO.md §4 trappola 17): dopo errori del driver NVIDIA durante
  queste prove, schermata blu 0x10E nel gestore della memoria video. Su quella P620
  DirectML non va più usato.
