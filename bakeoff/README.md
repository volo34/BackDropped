# Fase 0 — Bake-off di qualità

Serve a rispondere a **una domanda sola**: quale combinazione modello + raffinamento dà il
risultato migliore sulle tue foto, e quanto costa in secondi sulle tue macchine. Tutto il resto
del progetto (worker, shell extension, UI di selezione) si progetta dopo, sul vincitore.

Questo codice è **usa-e-getta ma versionato**: non finirà nel prodotto, ma i suoi risultati
(`results/results-<host>.json`) sono ciò che tara i profili hardware con numeri veri invece
che con stime.

## Setup

```powershell
cd bakeoff
py -m venv .venv

# torch: index diverso per macchina
#   PC A (Quadro P620 4 GB, Pascal → CPU-first)
.\.venv\Scripts\python.exe -m pip install torch torchvision --index-url https://download.pytorch.org/whl/cpu
#   PC B (RTX 2070 8 GB, Turing → CUDA)
# .\.venv\Scripts\python.exe -m pip install torch torchvision --index-url https://download.pytorch.org/whl/cu124

.\.venv\Scripts\python.exe -m pip install -r requirements.txt
```

## Il test set — serve la tua mano

Metti **15–25 foto tue** in `input/`. Non sono versionate (`.gitignore`). Il valore del bake-off
dipende interamente dal fatto che queste foto siano *difficili*: su un soggetto ben staccato su
fondo uniforme tutti i modelli sembrano perfetti e non impari niente.

Copri questi casi — idealmente uno per riga:

| Caso | Perché rompe i modelli |
|---|---|
| Capelli mossi **controluce** | il caso più difficile in assoluto: alpha semitrasparente su sfondo luminoso |
| Capelli scuri su **fondo scuro** | il modello non trova il bordo, e la fg-estimation non ha contrasto da cui separare |
| Pelo animale | migliaia di ciuffi sottili, banda incerta enorme |
| Tulle / velo / pizzo | trasparenza vera: l'alpha corretto è ~0.3, non 0 o 1 |
| Vetro, bicchieri, bottiglie | il "soggetto" è quasi tutto sfondo che si vede attraverso |
| Occhiali | montatura sottile + lenti semitrasparenti |
| Rami, foglie, erba alta | topologia complessa, tanti buchi piccoli |
| Reti, catene, grate | strutture regolari sottili che i modelli tendono a riempire |
| Motion blur | il bordo non esiste come discontinuità netta |
| **Più soggetti sovrapposti** | serve a vedere cosa fa il modello "saliente" quando la scelta è ambigua — è il caso che motiva la schermata di selezione |
| Almeno una foto da **20+ MP** | è dove si vede se il riporto a risoluzione nativa regge, e dove si misurano i tempi veri |
| Un soggetto **non-persona** (oggetto, cibo, prodotto) | i modelli matting sono tarati sui ritratti; qui si scoprono le regressioni |

## Smoke test — da lanciare prima di tutto

```powershell
.\.venv\Scripts\python.exe test_refine.py
```

Verifica le invarianti della pipeline su immagini sintetiche con alpha noto, **senza scaricare
un solo modello**. Controlla in particolare che `guided` e `cf` battano davvero il baseline
`none` sull'errore rispetto all'alpha vero, e che la foreground estimation rimuova il colore
dello sfondo dalla banda semitrasparente. Se questi test non passano, i risultati del bake-off
non vogliono dire niente.

Verifica anche `cv2.ximgproc`: `transparent-background` tira `opencv-python`, che va in
conflitto con `opencv-contrib-python` (entrambi forniscono `cv2`). Se il test segnala
`guidedFilter` assente:

```powershell
.\.venv\Scripts\python.exe -m pip install --force-reinstall --no-deps opencv-contrib-python
```

## Esecuzione

```powershell
# giro completo, modelli di default (~4 GB di pesi al primo avvio)
.\.venv\Scripts\python.exe run_bakeoff.py

# giro veloce per verificare che tutto funzioni, 2 foto, solo guided
.\.venv\Scripts\python.exe run_bakeoff.py --limit 2 --refine guided --models birefnet_matting

# quanto vale la foreground color estimation? confronto diretto
.\.venv\Scripts\python.exe run_bakeoff.py --no-fg-estimation --out out_nofg
.\.venv\Scripts\python.exe report.py out_nofg

# report
.\.venv\Scripts\python.exe report.py out
start out\report.html
```

Opzioni che contano:

- `--models` — `default` (6 modelli scelti per coprire lo spazio delle opzioni), `all`, o una lista.
- `--refine none,guided,cf` — `none` **non è un no-op**: è il baseline da battere, cioè
  esattamente quello che fanno i tool one-click (upscale bicubico dell'alpha e via). Serve a
  quantificare quanto valgono i passi successivi.
- `--fit stretch|letterbox` — `stretch` deforma l'aspect ratio ed è ciò che fa il codice
  ufficiale di BiRefNet (quindi la condizione di training); `letterbox` la preserva ma mostra al
  modello una distribuzione che non ha mai visto. Quale vinca su foto vere è empirico.
- `--max-pixels 12000000` — cap sui pixel per un giro rapido. Default 0 = nessun cap.
  **I tempi misurati con il cap non sono i tempi veri**: per quelli serve un giro senza cap.
- `--save-full` — salva anche il cutout PNG 16-bit a piena risoluzione. Pesante.

## Come si legge il report

Il default è la composizione su **magenta**. È un colore che non esiste nelle foto naturali,
quindi qualunque residuo di alone o di colore di sfondo non decontaminato si vede come frangia
colorata. Bianco e nero servono a beccare gli errori nell'altro verso.

**Il giudizio vero si fa sui crop 1:1 a risoluzione nativa**, non sulle immagini intere. Sono le
finestre con più pixel semitrasparenti — cioè dove i modelli si differenziano — e sono le
**stesse finestre per tutti i modelli** sulla stessa foto, così il confronto è onesto.

La tabella dei tempi è ordinata per velocità, ma la velocità non è il criterio di scelta: è un
vincolo. Il criterio è quello che vedi nei crop.

## Backend: perché il bake-off gira in PyTorch anche se il prodotto userà ONNX

Misurato su PC A (vedi [`results/BACKEND-BENCHMARK.md`](results/BACKEND-BENCHMARK.md) per i
numeri completi): ONNX Runtime è **1,9×** più veloce di PyTorch su CPU, e ONNX + DirectML
fp16 sulla Quadro P620 è **2,9×**, a parità esatta di output. Il backend di produzione sarà
quindi ONNX, non PyTorch.

Ma gli export ONNX pronti esistono solo per alcune varianti di BiRefNet — **non** per
`BiRefNet_HR`, `BiRefNet-matting`, `BiRefNet_HR-matting`, cioè proprio le più promettenti per
la qualità. Esportarle è lavoro reale.

Dato che i pesi sono gli stessi e l'alpha prodotto è identico (verificato: copertura FG 13,8%
in tutti i backend), la **classifica di qualità è indipendente dal backend**. Quindi: bake-off
in PyTorch per scegliere il vincitore, export in ONNX solo del vincitore.

```powershell
# per rifare il benchmark del backend
.\.venv\Scripts\python.exe bench_onnx.py --repeat 3
```

## Cosa NON è nel bake-off, e perché

- **SDMatte** (matting interattivo prompt-driven, ICCV'25, MIT) richiede il clone del repo vivo
  + i pesi di Stable Diffusion v2 (~5 GB) e su CPU/P620 non è eseguibile in tempi utili. È
  rilevante per il profilo hardware HIGH (RTX 2070) e per la Fase 4, non per decidere il default
  automatico. Va aggiunto in un secondo giro, sul PC B.
- **SAM 2.1 / SAM 3** sono i motori di *selezione* del soggetto, non di cutout: non producono
  l'alpha finale, producono la maschera del soggetto scelto che poi passa per questa stessa
  pipeline di raffinamento. Si valutano in Fase 4.
- **u2net / isnet-general** (i default di `rembg`) sono fuori dallo stato dell'arte da anni.
  `inspyrenet` è incluso come pavimento di confronto, per avere un riferimento di "com'era
  prima".

## Note tecniche

- `registry.pick_device()` non fa "c'è CUDA → usa CUDA". Una Quadro P620 da 4 GB non regge
  Swin-L a 1024 in fp32 (4.8 GB) e ha FP16 a 1/64 del rate: sarebbe più lenta della CPU. La
  soglia è 6 GB di VRAM, e FP16 si attiva solo da compute capability 7.0 (tensor core).
- Il closed-form matting (`--refine cf`) passa al **tiling con contesto** oltre 400k pixel
  incerti. Su una foto da 24 MP con capelli mossi la banda può contenere milioni di pixel e il
  solver esaurirebbe la RAM.
- L'alpha grezzo è calcolato **una volta** per (modello, foto) e riusato per tutti i metodi di
  refine: così la differenza fra `none`, `guided` e `cf` misura solo il raffinamento.
- Fuori dalla banda incerta l'alpha resta **esattamente** 0.0 o 1.0. Un raffinatore che sbaglia
  può peggiorare il bordo, ma non può bucare il soggetto né lasciare macchie di sfondo nelle
  zone piatte.
