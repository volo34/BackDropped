# STATO DEL PROGETTO — punto di ripartenza

Leggi questo file per primo. Aggiornato il 2026-11-30 (salvataggio del PNG, backend ONNX e l'app della Fase 2c, §7); prima il 2026-10-09, durante la **Fase 2**: la
pipeline è uscita da `bakeoff/` ed è diventata il pacchetto `removebg/`, e c'è un
motore a riga di comando (`python -m removebg`). Lo stato della fase è in §7.

---

## 1. Cosa è deciso, con i numeri

### Modello di cutout: `birefnet_hr_matting`

`ZhengPeng7/BiRefNet_HR-matting`, MIT, 2048². Vince su ogni metrica e su ogni foto,
su due macchine indipendenti.

| modello | bordo-MAE | SAD | Grad | licenza |
|---|---|---|---|---|
| **`birefnet_hr_matting`** | **0,0506** | **12,9** | **8,2** | MIT |
| `birefnet_hr` | 0,0648 | 16,6 | 12,7 | MIT |
| `birefnet_matting` | 0,0649 | 18,7 | 11,8 | MIT |
| `birefnet_lite` | 0,0810 | 26,1 | 15,1 | MIT |
| `rmbg2` | 0,0823 | 29,9 | 15,4 | CC BY-NC |
| `ben2` | 0,1141 | 33,8 | 30,9 | MIT |

Condizioni: PPM-100, 8 foto, alpha GT morbido, cap 8 MP. Riproducibile con
`run_bakeoff.py --models default`.

Fatti collegati:
- **La risoluzione da sola non paga.** `birefnet_hr` (2048²) pareggia
  `birefnet_matting` (1024²) sul bordo ed è peggiore su Grad, costando 5× il tempo.
  Paga la variante addestrata per il *matting*.
- **Il claim di BRIA su RMBG-2.0 non si riproduce** (90% vs 85%): qui perde contro
  `birefnet_matting` ed è pari a `birefnet_lite`, essendo più lento e CC BY-NC.
  Nota: PPM-100 sono ritratti, BRIA rivendicava scene complesse → non è una
  falsificazione generale.
- **BEN2 è il più veloce e il peggiore.** Produce l'alpha già a risoluzione nativa,
  quindi la sua banda incerta è la più stretta (1,7%).

### Backend: dipende dall'hardware, misurato

| macchina | backend | perché |
|---|---|---|
| **con CUDA** | PyTorch CUDA **fp16** | 0,13 s vs 13,64 s su CPU = **101×**; il miglior ONNX misurato fa 7,42 s |
| **senza CUDA** | ~~ONNX Runtime + DirectML fp16~~ → **onnxruntime CPU fp32** | **deciso dall'utente il 2026-10-10**: esatto, ~2× PyTorch CPU, nessuna dipendenza dal driver GPU. DirectML abbandonato. Vedi sotto e `ONNX-DIRECTML.md` |

**Revisione del 2026-10-10** (`ONNX-DIRECTML.md`): il verdetto di agosto su DirectML era
misurato solo sul `lite`, con un export impreciso (0,039 di scarto sui bordi) e su una P620
in throttling. Con l'export nuovo: `hr_matting` a 2048 su DirectML occupa **9,9 GB** di
VRAM (sulla 3060) e in fp16 dà un alpha **sbagliato** (0,257); onnxruntime **CPU fp32** è
esatto e 2,4× PyTorch CPU sul `lite` (PC A). Le righe qui sotto su DirectML valgono per
l'export di onnx-community.

- **fp16 non costa qualità**: divergenza massima **0,0005** di bordo-MAE su 18
  combinazioni, fra CPU fp32 e CUDA fp16.
- **Su DirectML fp32 va in `RUNTIME_EXCEPTION`** sia su 4 GB sia su 8 GB (export di
  onnx-community, agosto). Con l'export nuovo il fp32 su DirectML funziona sulla 3060.
- `onnxruntime-gpu` **≥ 1.27 è compilato per CUDA 13**; con torch `cu126` serve
  `<= 1.26`, altrimenti la DLL del provider cerca `cublasLt64_13.dll` e onnxruntime
  **ricade sulla CPU in silenzio**.
- **Non inseguire ONNX su CUDA**: l'inferenza è 0,13 s su un totale di 18–26 s.
  Sarebbe ottimizzare lo 0,7% del tempo.

### Raffinamento

- **`guided` è fuori dal percorso di prodotto**, fatto: il default di `refine_alpha`
  era `"guided"` — chi non sceglieva sceglieva il peggiore — e ora è `"none"`. La
  funzione resta per il banco di prova (`probe_guided.py`, `test_refine.py`).
  Non vince mai, su nessuna foto, con nessun
  modello, e su una foto da 24 MP raddoppia l'errore (bordo-MAE 0,0866 → 0,1515).
  Misura diretta: non corregge l'errore di localizzazione (0,0116 vs 0,0112 del
  baseline) perché fa un fit lineare locale di `src` sulla guida e riproduce
  l'alpha spostato. Non ha nozione dei colori FG/BG.
- **`cf` (closed-form) corregge la localizzazione** (0,0000 vs 0,0112) e su foto
  vere **scambia accuratezza media per nitidezza del bordo**: Grad −9% medio (−44%
  sulla foto con capelli mossi), bordo-MAE +12%. Identico su entrambi i modelli.
- Se includere `cf` è **una scelta percettiva, non metrica**. Proposta: `none` come
  default, `cf` come preset "massima qualità", decisione finale sulle foto
  dell'utente.
- **La foreground estimation (Germer) non è negoziabile**: è il passo che elimina
  gli aloni. Verificato: rimuove il colore dello sfondo dalla banda
  semitrasparente (blu 0,452 → 0,000 su scena sintetica). Costa 2,8–6,7 s a 24 MP.

### Ripetibilità

- **Qualità: deterministica.** 144 record, differenza massima **0,000000** su
  bordo-MAE *e* su Grad fra due giri identici. Una classifica non va ripetuta.
- **Tempi: rumorosi.** Rapporto giro2/giro1 per singolo record **0,53×–1,25×**. Su
  `out_bigres` molto più stabile (±5%): le foto grandi ammortizzano il rumore.
  **Non citare mai un tempo singolo come se fosse un fatto.**

### Hardware misurato

| | PC A (PC A) | PC B (`PC B`) |
|---|---|---|
| CPU | i7-10750H 6c/12t | i7-7700 4c/8t |
| GPU | Quadro P620 4 GB **sm_61** | RTX 2070 8 GB **sm_75** |
| RAM | 32 GB | 32 GB |
| Python | 3.12.10 | 3.14.2 |
| torch | 2.13.0+cpu | 2.13.0+cu126 |

Picco RAM `birefnet_hr_matting`: **12,4 GB su CPU**, **4,1 GB su GPU**. Un PC da
16 GB non regge il percorso CPU su foto grandi. Con onnxruntime CPU **16,0 GB** per
l'intero motore (13,4 con PyTorch, misurati allo stesso modo): ONNX-CPU.md.

---

## 2. IL COSTO DI `cf` — misurato, non più ipotizzato

Il profiler ha parlato. Report completo in [`CF-PROFILE.md`](CF-PROFILE.md); qui il
riassunto operativo.

**Il costo è il solver.** A piena risoluzione, sul percorso di produzione (tiling
compreso), macchina scarica: **`ichol` + `cg` = 76–89%**, `laplacian` 7–20%,
sottomatrici 1–4%.

| foto | modello | banda | incerti | `cf` (prima) | `cf` (ora) |
|---|---|---|---|---|---|
| ppm_04 24 MP | `hr_matting` | 1,97% | 473k | 10,89 s | **8,90 s** |
| ppm_08 13,5 MP | `hr_matting` | 3,78% | 509k | 15,88 s | **13,19 s** |
| ppm_08 13,5 MP | `birefnet_matting` | 6,27% | 844k | 25,37 s | **18,05 s** |
| ppm_04 24 MP | `birefnet_matting` | 4,63% | 1.110k | 35,45 s | **34,42 s** |

**Il tempo non segue i megapixel, segue la banda.** La foto da 24 MP con banda
stretta è la più veloce di tutte.

### Le quattro ipotesi: tre smentite, una confermata

- **A (il tiling moltiplica un costo fisso): SMENTITA.** La finestra unica è più
  veloce solo del 9–17%, e costa 6,1 GB di picco contro 0,8 GB. Il tiling è in parte
  una *cura*: spezzando il dominio riduce il condizionamento (45 iterazioni in
  finestra unica contro 13–44 per tile).
- **B (fancy indexing su sparse): SMENTITA.** `L_U`+`R` sono l'1–4%.
- **C (retry di `ichol`): SMENTITA.** Shift `1e-3` accettato al primo tentativo
  sempre: `_ICHOL_SHIFTS` funziona già.
- **D (iterazioni del `cg`): CONFERMATA**, ma non "taglia `maxiter`" (il residuo è
  ~1e-8, converge da sé). Le iterazioni crescono con la dimensione — **13 → 22 → 45
  → 80** sulla scala 2/4/13,5/24 MP — perché il precondizionatore si indebolisce
  con la scala.

**`nnz == 25·n` esattamente** su ogni finestra (`cf_laplacian` alloca 25 entry per
pixel a prescindere dagli incerti): confermato, ma governa la **memoria**, non i
secondi.

### Già applicato a `refine.py`

`_ICHOL_DISCARD_THRESHOLD = 1e-3` (il default di pymatting era 1e-4) e
`_CG_RTOL = 1e-6` (era 1e-7, mai scelto: ereditato). Guadagno **da −29% a −3%**, non
uniforme; qualità invariata (al massimo 23 pixel su 24 M oltre 1/255, bordo-MAE
stabile alla quinta cifra); `test_refine.py` verde.

Oltre `dt=1e-3` il `cg` esplode: a 1e-2 è 1,44–1,84× *peggio*, e `jacobi` è 4–5×
peggio. Costruire `ichol` è lavoro che si ripaga.

### La banda: `_adaptive_band_px` è tarato al contrario

Sweep di `band_px` da 2 a 12 sulle quattro combinazioni (`cf_band_*.json`). La
qualità è deterministica, quindi questi ordinamenti sono fatti, non misure rumorose.
Una **banda fissa a 3** batte la regola adattiva su bordo-MAE **4/4**, Conn **4/4**,
SAD **4/4**, Grad **3/4** e tempo **4/4**.

| caso | auto | @auto | @3 | × tempo | Δ Grad |
|---|---|---|---|---|---|
| ppm_04 + `hr_matting` | 5 | 8,76 s | 8,15 s | 0,93 | −5,3% |
| ppm_04 + `birefnet_matting` | 7 | **34,70 s** | **10,57 s** | **0,30** | −13,3% |
| ppm_08 + `hr_matting` | 4 | 13,48 s | 11,71 s | 0,87 | +1,3% |
| ppm_08 + `birefnet_matting` | 6 | 17,49 s | 11,04 s | 0,63 | −18,8% |

`Conn` — la metrica che misura proprio le strutture che si spezzano — **cresce in
modo monotono con la banda in tutti e quattro i casi**: allargare non protegge i
capelli sottili, li degrada. Era una precauzione contro un problema che non si
verifica.

Nel caso peggiore (`birefnet_matting` su 24 MP, `scale` 5,86 → banda 7) `cf` costa
34,70 s **e peggiora tutto**: a banda 10 il Grad supera perfino il baseline `none`.

**L'occhio è meno netto dei numeri.** Ritagli 1:1 in `results/cf_band_crops/`
(generati con `cf_band_crops.py`): sui **capelli controluce** banda 2, 3 e 6 sono
quasi indistinguibili — tutte recuperano le ciocche che `none` perde. Sul **vetro**
(il ritaglio critico di ppm_08 è il bicchiere, non i capelli) la banda stretta è
visibilmente più pulita. Quindi il motivo per stringere è **il tempo a parità di resa
visibile**, non un salto di qualità che si vede.

### Ma il 3 è stato bocciato da `test_refine.py`, e aveva ragione

Applicata la banda 3, la suite è passata da 8/8 a 7/8: cade «`cf` batte il baseline
`none`» sulla scena sintetica, che ha un bordo vero morbido su **12 px nativi** (3 px
alla griglia del modello). Lì c'è una **soglia**, non una degradazione graduale:

| banda | 2 | 3 | 4 | 5 | 6 |
|---|---|---|---|---|---|
| errore, downsample perfetto | 0,00241 | 0,00244 | **0,00000** | **0,00000** | **0,00000** |
| errore, con errore di modello | 0,00351 | 0,00359 | 0,00278 | 0,00086 | **0,00000** |

Sotto la 4 la banda non copre la transizione vera, il trimap dichiara CERTI dei pixel
genuinamente semitrasparenti e `cf` li inchioda a 0 o 1. I ritratti di PPM-100 hanno
bordi troppo netti per accorgersene; **un soggetto fuori fuoco o mosso no** — ed è il
caso in cui `cf` serve di più.

**Applicato: `refine.BAND_PX = 4`**, la più stretta che soddisfa entrambe le evidenze.
Totale sulle quattro combinazioni **74,43 s → 47,78 s (0,64×)**, Grad −11,5% e −10,3%
sui due casi peggiori, invariato sugli altri due. `test_refine.py` di nuovo 8/8.
La vecchia regola resta in `refine._legacy_adaptive_band_px` per poterla rimisurare.

**La regola giusta non è comunque un numero fisso**: dovrebbe derivare dalla morbidezza
già presente in `alpha_coarse`, non dal downscale né da una costante. Non fatto.

Limite: tre foto, tutte ritratti PPM-100 (verificato guardandole); tulle, reti e pelo
animale mai provati, `bakeoff/input/` è ancora vuota.

Correzione: avevo scritto che il costo va come ~incerti^1,7. **Quell'esponente non
vale per la banda** — viene dalla scala di risoluzioni, dove cresce anche l'area
delle finestre. A risoluzione fissa, cambiando solo la banda, l'esponente misurato è
**0,53–1,49**. La banda resta la leva migliore, ma perché migliora *anche la
qualità*, non perché il costo esploda.

### Fuori dal test set il costo esplode: 1,2–222 s

8 foto da Pexels sulle categorie mai provate (`probe_wild.py`, dati in
`wild_*.json`, `birefnet_matting` su CPU, senza ground-truth):

| foto | MP | morbido | banda @4 | incerti | **`cf` @4** |
|---|---|---|---|---|---|
| capelli controluce che volano | 24,0 | 8,74% | 12,76% | 3,06 M | **213,5 s** |
| tulle bianco su bianco | 10,7 | **40,71%** | **55,94%** | 5,97 M | **93,1 s** |
| capelli ricci | 24,0 | 5,39% | 8,05% | 1,93 M | 44,5 s |
| tulle con soggetto | 24,0 | 2,11% | 3,88% | 0,93 M | 38,9 s |
| capelli afro | 24,0 | 3,83% | 6,34% | 1,52 M | 36,8 s |
| calice di vino | 11,3 | 8,21% | 10,02% | 1,13 M | 29,8 s |
| rete, dettaglio | 10,0 | 6,13% | 15,01% | 1,51 M | 17,3 s |
| rete su bokeh | 9,0 | 10,99% | **29,15%** | 2,62 M | **16,5 s** |
| rete, recinto | 9,0 | 2,38% | 9,56% | 0,86 M | 12,0 s |
| pelo di cane | 9,3 | 4,09% | 5,89% | 0,55 M | 11,7 s |
| due donne che si abbracciano | 10,7 | 2,44% | 4,09% | 0,44 M | 10,7 s |
| capelli mossi (studio) | 24,0 | 1,18% | 2,66% | 0,64 M | 10,6 s |
| gruppo di amici | 10,7 | 1,89% | 5,00% | 0,53 M | 10,2 s |
| capelli mossi (B/N) | 10,7 | 2,86% | 4,98% | 0,53 M | 8,9 s |
| abbraccio ravvicinato | 13,5 | 1,41% | 2,91% | 0,39 M | 8,2 s |
| cane controluce nel campo | 10,7 | 0,51% | 1,17% | 0,12 M | 1,2 s |

**Su PPM-100 il range era 7,8–14,0 s. Nel mondo vero è 1,2–213,5 s.** Quasi quattro
minuti per una foto. Il campione di tre ritratti sottostimava il caso peggiore di
**15×**. Per un prodotto che promette «click destro → il cutout compare» è un
problema di premessa, non di taratura.

E il costo **non segue nessuna grandezza ovvia**: la rete su bokeh ha 2,62 M di
incerti e costa 16,5 s, i capelli controluce ne hanno 3,06 M e costano 213,5 s —
**13× di differenza a parità di incerti**. Il tulle ha il doppio degli incerti dei
capelli e costa meno della metà. Ripetibilità: fra due giri gli stessi casi hanno dato
222,3 → 213,5 s e 111,1 → 93,1 s, cioè fino al 16%; i rapporti qui sopra sono di 13×,
quindi reggono.

**`band_px` conta molto meno su questi soggetti**: fra banda 2 e 6 la banda incerta
si muove del +4% sul tulle e del +5% sul vetro, contro il **+180%** sui ritratti.
`build_trimap` prende la banda come **unione** di pixel intrinsecamente incerti e
anello morfologico: quando il modello e' gia' morbido domina il primo termine. Quindi
la scelta di banda pesa sui bordi netti, cioe' dove sbagliarla costa meno — e
`build_trimap` fa gia' in parte l'adattamento alla morbidezza indicato sopra.

**Il tulle bianco su bianco non e' un problema di `cf`**: non ha soggetto saliente, e
il modello produce una mappa di trasparenza dell'intera immagine (40,71% morbido).
Serve la selezione del soggetto (Fase 4), non una taratura.

### Le due leve che restano

1. ~~**La geometria del tiling**~~ — **risolto.** Le cuciture fra tile erano visibili
   (salti fino a 0,227 contro una mediana di 0,0083). Ora le finestre si **fondono**
   con una rampa di peso invece di tagliarsi: le due cuciture vere scendono a 0,0070 e
   0,0068, cioè al livello della mediana. Costa +3–7% di tempo, qualità invariata
   (±0,3% sul bordo-MAE). Correzione: le cuciture erano **due**, non tre — la terza
   era un bordo vero della foto a 1 px da un confine per coincidenza. Vedi
   `CF-PROFILE.md` §11.
2. **Un precondizionatore che regga la scala** — pyamg (multigrid algebrico) su
   `L_U`. **`vcycle` di pymatting NON è applicabile**: vuole una griglia
   rettangolare, `L_U` è il sistema ridotto ai soli incerti.

### Due trappole da non ripetere

- **Non estrapolare da un tile solo.** `tempo_di_un_tile × n_tiles` sbaglia di
  **0,71× e 2,05×** contro la realtà — in entrambe le direzioni. Misurando tutti i
  tile il rapporto stima/realtà è 0,96–1,04.
- **Non misurare tempi con un altro esperimento in corso.** Gli stessi giri sotto
  contesa si gonfiano fino al **56%**. Solo i `cf_alltiles_*` sono puliti.

---

## 3. Cosa NON è stato fatto

- **Selezione dei soggetti: nulla.** Verificato empiricamente che i 6 modelli
  testati **non fanno scegliere niente**: dati due soggetti sovrapposti,
  `birefnet_matting` li prende entrambi fusi in un alpha. Catalogo delle opzioni in
  [`MODELLI.md`](MODELLI.md).
- **SAM 2.1, SAM 3, SDMatte, EfficientSAM3: mai eseguiti.**
- **Export ONNX di `birefnet_hr_matting`: non esiste** su HuggingFace e non è mai
  stato tentato. `onnx-community` copre solo `BiRefNet`, `BiRefNet_lite`,
  `BiRefNet_512x512`, `BiRefNet-COD`, `BiRefNet-HRSOD_DHU`. Il codice remoto usa
  `kornia`, quindi non è garantito che si tracci.
- **Worker persistente, CLI, shell extension, installer: niente.** Solo progettati
  nel piano.
- **Il test set dell'utente**: `bakeoff/input/` contiene **16 foto da Pexels**
  (capelli controluce/mossi/ricci/afro, pelo, tulle, vetro, reti, soggetti multipli)
  usate per §2, ma **senza ground-truth**: servono per i costi e per il giudizio a
  occhio, non per le metriche. Mancano ancora foto vere dell'utente.
- **`--fit letterbox`** implementato ma mai confrontato con `stretch`.
- **Benchmark del backend con l'EP CUDA funzionante**: mai eseguito (serve
  `onnxruntime-gpu<=1.26`). Il codice per farlo è pronto, ma è curiosità: vedi §1.
- **Una banda derivata dalla morbidezza di `alpha_coarse`** invece che da una costante:
  è la regola giusta e non è stata scritta (§2).
- **La banda su soggetti non-ritratto**: vetro, tulle, reti, pelo animale. È il limite
  dello studio sulla banda, e dipende dal test set dell'utente che non esiste ancora.
- **Taratura di `CF_TILE` / `CF_TILE_CONTEXT`**: mai fatta.
- **pyamg come precondizionatore di `L_U`**: mai provato.
- **Ri-misura di `cf` su GPU dopo l'ottimizzazione**: i numeri di §2 sono di PC A.
  `cf` è CPU in ogni caso, ma il peso *relativo* sul totale della macchina con la
  2070 va rifatto.

---

## 4. Le trappole in cui sono già caduto — non ripeterle

### PowerShell 5.1 (tre bug, tutti nel packaging)

1. **`$ErrorActionPreference = "Stop"` + `2>&1` su eseguibili nativi**: ogni riga di
   stderr diventa un errore *terminante* anche a exit code 0. Un
   `libpng warning` uccideva il run. → usare `Continue` e controllare i codici di
   uscita.
2. **UTF-8 senza BOM letto come CP1252**: un em-dash (`E2 80 94`) diventa
   `â€"` e quella virgoletta apre una stringa che non si chiude. L'errore punta a una
   riga a caso 80 righe sotto. → **gli `.ps1` devono restare ASCII puro**;
   `make_package.ps1` lo verifica e rifiuta di costruire altrimenti.
3. **`$Args` come nome di parametro di funzione**: è una variabile automatica, il
   binding si rompe *senza errori* e python viene invocato nudo, usando i default.
   Lo script "funziona" misurando la cosa sbagliata. → usare `$PyArgs` e parametri
   nominali.

### Verifiche che non verificano

4. **`ort.get_available_providers()` elenca i provider COMPILATI, non quelli
   istanziabili.** Il mio controllo passava, il provider non funzionava, e il
   benchmark riportava `onnx/cuda 7,42 s OK` misurando la CPU (identico al 7,44 s
   della CPU). → `check_ep.py` crea una sessione vera e rilegge
   `sess.get_providers()`. **È l'unico controllo valido.**
5. **Pillow non sa scrivere RGBA a 16 bit**: passare da Pillow per reiniettare
   EXIF/ICC declassava l'output a 8 bit senza errori. → i chunk `iCCP` ed `eXIf` si
   scrivono a mano (`_inject_png_metadata`).
6. **Guided filter con `eps` nella scala sbagliata**: guida uint8 (0–255) e `src`
   float32 [0,1] → `eps=1e-4` equivale a zero, il filtro divide per varianze quasi
   nulle. Sintomo: massa del soggetto che oscilla fra 97% e 205% al variare del
   raggio, **non monotona** — firma di un bug numerico, non di taratura.
7. **Il trimap cancellava le strutture sottili**: erodere di `band_px` distrugge
   qualunque struttura più sottile di `2*band_px`; l'intera struttura finiva nella
   banda *senza un pixel certo da cui propagare*. → `_protected_core` tiene lo
   scheletro fra i pixel certi.

### Metodologia

8. **Non tarare la larghezza della banda su un ground-truth binario.** DIS5K ha
   maschere binarie (misurato: 0,00% di pixel semitrasparenti): contro quel
   riferimento ogni ammorbidimento è un errore, quindi ottimizzarci sopra porta a
   "nessun raffinamento" — la conclusione sbagliata per i capelli.
9. **Un downsample perfetto rende l'upscale bicubico ottimale per costruzione.** Un
   test che chiede a un raffinatore di batterlo misura un'impossibilità. Serve un
   alpha grezzo con **errore di localizzazione** realistico
   (`_coarse_with_model_error`).
10. **I parquet di DIS5K sono ordinati per tassonomia**: i primi N campioni sono sei
    borse e quattro gioielli, non un campione. Serve lo striding.
11. **`opencv-python` e `opencv-contrib-python` si escludono** (entrambi installano
    `cv2/`): l'ultimo installato decide se `cv2.ximgproc` esiste. Per questo
    `transparent-background` è fuori dalle dipendenze.
12. **I due bundle `out_bigres` NON sono sulle stesse foto.** `results-PC_A` usa
    ppm_00 / ppm_04_27378578609 / ppm_08 (15,6 / 24,0 / 13,5 MP);
    `results-PC_B` usa ppm_00 / ppm_01 / ppm_04_**35463429630** (15,6 / 17,9 /
    10,0 MP). Due foto su tre sono diverse, e i due `ppm_04` hanno lo stesso prefisso
    ma sono **immagini diverse**: il download di PPM-100 ha prodotto un ordinamento
    diverso sulle due macchine. Il bordo-MAE varia 0,0695–0,1198 fra foto sullo
    stesso modello, quindi confrontare le medie fra i due bundle non misura niente.
    **Confrontare sempre per singolo nome file.**
13. **Non estrapolare un costo da un campione solo.** `tempo_di_un_tile × n_tiles`
    sbaglia di 0,71× e 2,05× contro la realtà, in entrambe le direzioni: non è
    nemmeno un limite superiore. Vedi §2 e `CF-PROFILE.md`.
14. **Non cronometrare mentre gira un altro esperimento.** Gli stessi giri sotto
    contesa di CPU si gonfiano fino al 56%, ben oltre la soglia del 25% di
    `REPRODUCIBILITY.md`. La qualità invece resta deterministica e si può misurare
    in parallelo senza problemi.
15. **Un tempo di avvio dipende dalla cache del disco di Windows.** Lo stesso
    `import torch` costa 6,7 s nel primo processo dopo una pausa e 1,5 s mezz'ora
    dopo. I 56 s di avvio di agosto erano in gran parte questo (più attese di rete
    verso HuggingFace), e a cache calda sono diventati 10 s. Dire sempre in quale
    dei due casi si è misurato. Vedi `STARTUP-PROFILE.md`.

### Windows e i processi figli

16. **Mai un thread che legge stdin in modo bloccante, se stdin è una pipe.** Il
    motore si piantava per sempre importando numpy: una `ReadFile` sincrona pendente
    su una pipe blocca ogni `GetFileType` sullo stesso handle, e il runtime C di una
    DLL lo chiama quando si inizializza. Da console non succede, quindi la prova a
    mano passava e quella da processo figlio no. Trovato con
    `faulthandler.dump_traceback_later`. → `_StdinCancel` in `removebg/__main__.py`
    sbircia la pipe con `PeekNamedPipe` e non resta mai in attesa.
17. **Al primo errore del driver GPU, quella GPU non si usa più.** Il 2026-10-09 la
    P620 surriscaldata ha dato uscite tutte a zero ed errori `nvlddmkm`; ho fatto
    "ancora una prova" e mezz'ora dopo PC A è andato in schermata blu (0x10E). Prima di
    un carico lungo su GPU: temperatura e `clocks_event_reasons` (`nvidia-smi`). Misure
    pesanti in un processo a sé con un limite sulla RAM (`RamGuard` in
    `export_onnx.py`). Un'uscita tutta a zero non è un risultato: `check` la scarta.
    Il dump si legge con `cdb` dentro il pacchetto WinDbg
    (`Get-AppxPackage Microsoft.WinDbg`, cartella `amd64\`).

---

## 5. Mappa dei file

```
removebg/                IL PRODOTTO. Installato nel venv di bakeoff con
                         `pip install -e .` dalla radice; gli script del banco di
                         prova fanno `from removebg import refine`
  refine.py              LA PIPELINE. trimap, raffinamento, foreground estimation,
                         IO 16-bit con metadati. Il cuore tecnico.
  registry.py            9 modelli dietro un'unica predict(). pick_device() vale
                         SOLO per PyTorch, non per ONNX (commento nel file).
  metrics.py             SAD, MSE, Grad, Conn, band-MAE, IoU
  presets.py             veloce / normale / massima: modello + raffinamento
  pipeline.py            una foto dall'inizio alla fine, con avanzamento,
                         annullamento e scrittura atomica
  __main__.py            il motore: `python -m removebg --preset X file...` o
                         `--files-from elenco.txt`, eventi JSON su stdout, `cancel` e
                         `skip <indice>` su stdin. Il contratto e' nel docstring del file

app/                     L'APP (Fase 2c). .NET 10, `RemoveBackground.slnx`
  RemoveBackground.Core/ la logica, senza WinUI e testata: riga di comando, eventi del
                         motore, lotti e coda, barra per stadi pesati, avvio e
                         annullamento del motore, Job Object, impostazioni
    CommandLine.cs       `--preset X file...` / `--input-files elenco.txt`
    EngineEvent.cs       una riga JSON di stdout -> evento; righe rotte ignorate
    EngineRunner.cs      lancia il motore (stdin sempre pipe), log stderr per lotto
    EngineSettings.cs    `removebg.settings.json` accanto all'exe (facoltativo):
                         PythonPath, EngineArgs, LogDirectory
    BatchQueue.cs        righe e lotti, stato per riga, avanzamento nel tempo
    QueueController.cs   un motore alla volta, lotti in ordine di arrivo
    StageProgress.cs     pesi degli stadi e secondi misurati per device/preset
    JobObject.cs         KILL_ON_JOB_CLOSE: nessun motore sopravvive all'app
  RemoveBackground.Core.Tests/  77 test xUnit; `FakeEngine/fake_engine.py` e'
                         il motore finto (sequenze registrate, fatal, uscita brusca)
  RemoveBackground/      la finestra WinUI 3, unpackaged e self-contained
    Program.cs           istanza singola (AppInstance), redirect della seconda
    App.xaml.cs          richieste in coda, collegamento al controller
    MainWindow.xaml(.cs) righe per file, testata, InfoBar, chiusura (spec §5.1)
    FileJobView.cs       testi e visibilita' delle righe
    Explorer.cs          doppio clic: Explorer col cutout selezionato, senza
                         processi figli
    ShellIntegration.cs  --register-shell-extension / --unregister-shell-extension
                         e l'interruttore delle Impostazioni (Fase 3)
  RemoveBackground.Core/ShellMenu.cs  logica pura del menu: filtro immagini, testi
                         col modello, riga di comando (>8000 car. -> elenco),
                         elenchi temporanei; compilato anche nell'estensione
  RemoveBackground.Core/ShellRegistration.cs  registrazione per utente (HKCU) e
                         copia versionata delle DLL in %LOCALAPPDATA%
  RemoveBackground.ShellExtension/  l'estensione (net48, SharpShell 2.7.2) caricata
                         da explorer.exe; finisce in shell\ accanto all'exe
  RemoveBackground.ShellExtension.Tests/  harness COM (net48) contro un exe finto

bakeoff/
  run_bakeoff.py         matrice modelli x refine, con --gt per le metriche.
                         --res forza la risoluzione del modello (0 = quella dello spec)
  report.py              contact sheet HTML: magenta come sfondo diagnostico,
                         crop 1:1 sulle stesse finestre per tutti i modelli
  fetch_testset.py       PPM-100 (alpha morbido, 1080p-4K, nessun accordo),
                         DIS-TE4 (binario, strutture minuziose), AIM-500 (gated)
  make_bigres_subset.py  le N foto piu' grandi, per il run senza cap
  test_refine.py         9 gruppi di test. DA LANCIARE SEMPRE PRIMA DEL BAKE-OFF
  test_engine.py         il motore visto da fuori: eventi, file rotto, annullamento,
                         sovrascrittura, metadati, identita' bit per bit col banco,
                         `--files-from`, `skip`, pulizia del `.tmp`, cutout bloccato
  startup_profile.py     scompone l'avvio a freddo del motore, passo per passo
  time_batch.py          cronometra un lotto intero dal lancio all'uscita, come l'app
  png_compress.py        tempo e dimensione del PNG per encoder e azzeramento
  onnx_mem.py            picco di RAM di onnxruntime CPU per opzioni di sessione
  export_onnx.py         export ONNX di BiRefNet (deform_conv2d riscritta per DirectML),
                         conversione fp16, verifica dell'alpha contro PyTorch
  test_models.py         verifica che i modelli si carichino (scarica pesi)
  bench_onnx.py          backend: torch cpu/cuda vs ONNX cpu/dml/cuda
  check_ep.py            l'unico controllo valido di un execution provider
  profile_cf.py          profila cf stadio per stadio su una scala di risoluzioni;
                         --probe misura TUTTI i tile invece di estrapolarne uno
  cf_geometry.py         geometria del tiling: area delle finestre, sovrapposizione
  cf_scaling.py          come scala ogni stadio con area e incerti
  cf_summary.py          riassume i cf_profile_*.json
  cf_rtol.py             sweep della tolleranza del cg: tempo contro deriva dell'alpha
  cf_precond.py          sweep del precondizionatore (ichol dt=..., jacobi):
                         separa il tempo di costruzione da quello delle iterazioni
  cf_band.py             sweep di band_px: costo contro qualita', con il baseline
                         `none` come pavimento e il ginocchio del Grad
  cf_band_crops.py       ritagli 1:1 su magenta + alpha in grigio, stesse finestre per
                         tutte le bande: serve a decidere a occhio, non a metrica
  probe_wild.py          la pipeline su soggetti senza ground-truth (vetro, tulle,
                         pelo, mosso, reti, soggetti multipli): banda, geometria del
                         tiling, costo di cf
  cf_cost_model.py       il costo di cf e' prevedibile dalla geometria? (no)
  cf_contrast.py         lo spiega il contrasto locale nella banda? (no, r = -0,14)
  cf_probe_estimate.py   risolvere K tile e scalare: 0,85-1,28x, l'unico che funziona
  make_cutouts.py        i cutout FINITI: cf + foreground estimation -> PNG 16 bit con
                         alpha, piu' contact sheet su scacchiera e ritagli 1:1 su
                         magenta e su bianco. Serve per guardare, non per misurare
  probe_guided.py        diagnostica del raggio del guided filter
  analyze_bundle.py      rilegge e confronta i bundle di piu' macchine
  collect_results.py     assembla il bundle da rimandare (~2 MB)
  make_synthetic_set.py  6 scene sintetiche difficili, per collaudare la catena
  results/               TUTTI I FINDINGS + i JSON delle due macchine
  incoming/              bundle ricevuti (PC B, -2, -3)

dist/RUN.ps1             (tolto per la pubblicazione, resta nella storia di git) runner plug and play per altre macchine. `-App`: prova
                         dell'app vera (ambiente + controllo GPU, motore da riga di
                         comando coi tempi, app guidata, log) in `<NOMEPC>-app-<data>\`
make_package.ps1         (tolto per la pubblicazione) costruisce il pacchetto (-IncludeWeights per 4,26 GB).
                         `-App` -> `RemoveBackground-App\` (app pubblicata self-contained
                         + removebg\ + foto di prova, ~0,26 GB; con -IncludeWeights
                         anche i pesi dei 4 modelli del selettore)
```

### Documenti in `results/`, in ordine di lettura

1. **`STATO.md`** ← questo file
2. `MODELLI.md` — catalogo dei modelli: cosa fanno, cosa costano, cosa manca
3. **`CF-PROFILE.md`** — dove finiscono i secondi di `cf`, e cosa è stato applicato
4. `MODEL-BAKEOFF.md` — classifica dei 6 modelli, cap 8 MP
5. `BIGRES-BAKEOFF.md` — piena risoluzione, il compromesso di `cf`
6. `DYNAMIC-BAKEOFF.md` — `birefnet_dynamic` provato e scartato
7. `GPU-BAKEOFF.md` — RTX 2070, 87× sull'inferenza
8. `BACKEND-VERDICT.md` — la decisione sul backend
9. `BACKEND-BENCHMARK.md` — primo benchmark (con avvertenza in testa)
10. `PIPELINE-FINDINGS.md` — i tre bug della pipeline e il finding su `guided`
11. `REPRODUCIBILITY.md` — quanto fidarsi dei numeri

---

## 6. Vincoli e decisioni dell'utente

- **Uso personale** → RMBG-2.0 (CC BY-NC) ammesso, ma perde comunque.
- **Selettore di modelli nel prodotto**: deciso. Non un vincitore unico ma una
  frontiera qualità/tempo, con default per profilo hardware. `registry.py` è già la
  base.
- **Shell extension legacy** (`IContextMenu` via SharpShell, come FileConverter),
  accettando che su Win11 stia sotto "Mostra altre opzioni".
- **Selezione soggetti**: rimandata, ma l'utente vuole **più modelli fra cui
  scegliere caso per caso**. Serve il catalogo → `MODELLI.md`.
- Due macchine da supportare: PC A (CPU-first) e PC B (CUDA).

Prese il **2026-10-09** per la Fase 2 (erano le D1–D8 di `docs/FASE-2-WORKER-CLI.md`):

- **Architettura alla FileConverter**: un'app **C#** mostra una barra per file e lancia
  il motore Python, come FileConverter lancia ffmpeg. Un processo per lotto.
- **RAM occupata solo mentre si lavora**, liberata a fine lotto. Il worker che teneva il
  modello in memoria per 10 minuti è bocciato. Anche il processo residente "vuoto" è
  bocciato, dopo la misura dell'avvio (`STARTUP-PROFILE.md`).
- Tre preset: `veloce`, `normale`, `massima`.
- Output `foto_cutout.png` accanto all'originale, che **sovrascrive** (in modo atomico).
- Se il motore muore, l'app mostra l'errore **senza ritentare**.
- La GPU di PC A (ONNX + DirectML) **dopo** il motore, come passo a sé.

## 7. Il prossimo passo

L'ottimizzazione di `cf` è fatta (§2) ma **il test su foto vere ha riaperto una
questione di prodotto**: nel caso peggiore `cf` costa **222 s**, e non è un tempo che
la GPU risolve — `cf` è CPU in ogni caso, l'inferenza è 87× più veloce, il
raffinamento no.

La politica c'è ed è implementata. Ha un vincolo
misurato: **il costo NON è prevedibile da grandezze economiche** (CF-PROFILE.md §10).

- **Geometria** (incerti, area delle finestre, numero di tile — tutto noto dal trimap
  in meno di un secondo): il miglior modello sottostima di **3,15×** proprio il caso
  peggiore. Inutilizzabile.
- **Contrasto locale nella banda**: correlazione **r = −0,14**, nulla. Ipotesi del
  condizionamento smentita.
- **Risolvere 3 tile su ~30 e scalare**: **0,85×–1,28×** su tutti e 16 i casi, con
  tendenza a sovrastimare. **Funziona.**

**Implementato** in `_refine_band_closed_form`: le finestre si enumerano con carico e
solvibilità noti dal trimap, si risolvono dalla più carica alla meno, e dopo
`_ESTIMATE_AFTER_TILES = 3` la callback `progress(fatti, totali, spesi, stima)`
riporta la stima. `should_cancel()` interrompe con `CfCancelled` **senza risultato
parziale** — un `cf` a metà lascerebbe una cucitura fra la parte raffinata e il resto.

Stima dopo 3 tile su 8 casi misurati: **0,80×–1,34×**, e converge dal basso
(`capelli_controluce`: 298 s a 3 tile, 262 a 10, 235 a 20, 223 reali). L'utente vede
un tempo che scende, non che sale.

Due trappole già pagate nel costruirla, entrambe stimavano **0,2 s su 93 s**: i tile
in ordine raster cadono su finestre vuote, e i tile con più incerti sono quelli
**senza pixel certi**, che il solver salta. Filtrati sulla solvibilità (almeno un FG e
un BG nella finestra), estrapolando **sugli incerti** e non sul conteggio.

### La Fase 2 — dove siamo (2026-10-09)

Piano originale in [`docs/FASE-2-WORKER-CLI.md`](../../docs/FASE-2-WORKER-CLI.md), con
in testa l'aggiornamento di oggi: le decisioni sono prese (§6) e l'architettura è
cambiata.

Fatto:

- **2a**: `refine`, `registry` e `metrics` spostati in `removebg/` (`git mv`, la storia
  resta). `test_refine.py` è verde senza modifiche, a parte la riga di import.
- **2b**: il motore `python -m removebg`. Carica il modello una volta per lotto, scrive
  `foto_cutout.png` in modo atomico, si annulla con `cancel` su stdin, ed è offline se i
  pesi sono già in cache.
- **La misura dell'avvio** (`STARTUP-PROFILE.md`): **10–11,5 s a cache calda**, non 56.
  Su PC A il costo vero è l'inferenza: **138 s** per foto con `hr_matting` su CPU.
- **I lotti cronometrati** (`time_batch.py`, preset `veloce`): 1 foto 35,4 s, di cui il
  21% di avvio; 10 foto 248 s, di cui il 3%. Il salvataggio PNG a 16 bit costa il 18%
  (fino a 10,7 s su 24 MP), più della foreground estimation: è una leva da misurare.

### ONNX + DirectML, 2026-10-09: export fatto, P620 abbandonata dopo un crash

`bakeoff/export_onnx.py` esporta BiRefNet in ONNX (`export`, `fp16`, `check`). I file
stanno in `bakeoff/cache/onnx/` (non versionati): `hr_matting` 941 MB fp32, 606 MB fp16.

- **`deform_conv2d` riscritta** (`deform_conv2d_portable`): il convertitore usato da
  onnx-community non funziona più con torch 2.13, e DirectML **non esegue
  `GridSample`** (300 nodi finivano su CPU). Ora è fatta di `Gather` + `MatMul`, con le
  coordinate separate in base intera + offset: esatta in fp16 (errore di posizione
  0,004 px contro 0,25 della versione ingenua). Identica a torchvision: 10⁻¹⁵ in fp64.
- **Conversione fp16**: prima si ripiega l'aritmetica delle forme con l'ottimizzatore
  BASIC di onnxruntime, poi si correggono i `Cast` verso float32 che `onnxconverter-common`
  lascia sbagliati.
- **`lite`, alpha contro PyTorch sui bordi morbidi**: onnxruntime CPU fp32 0,00000, fp16
  0,00046; DirectML fp16 sulla Intel UHD 0,004; l'export fp16 di onnx-community su
  DirectML 0,039.
- **onnxruntime CPU è 2,4× PyTorch CPU** sul `lite` (6,9 s contro 16,6 s), con lo
  stesso alpha. Su `hr_matting` non è stato misurato (vedi sotto).
- **La P620 non va usata con DirectML.** Era in throttling termico (139 MHz su 1455,
  78–82 °C): DirectML impiegava 129 s dove ad agosto ne impiegava 5,6, restituiva uscite
  tutte a zero e il driver registrava errori `nvlddmkm`. Alle 19:21 PC A è andato in
  **schermata blu 0x10E** (`dxgmms2!VIDMM_GLOBAL::InitPagingProcessVaSpace`: il gestore
  della memoria video stava reinizializzando una scheda). Vedi §4 trappola 17.

Prossimi passi, in ordine:

1. ~~Misure sulla 3060~~: **fatte** il 2026-10-09 (`incoming/PC_C/`, letti in
   `ONNX-DIRECTML.md` e `STARTUP-PROFILE.md`). Con CUDA: `normale` 10 foto in 61,2 s, avvio
   ~4 s, e **il salvataggio PNG è metà del tempo**. DirectML: vedi la revisione in §1.
   Il pacchetto si ricostruisce con `make_package.ps1 -Fase2` e si lancia con
   `RUN.ps1 -Fase2`.
2. ~~Compressione del PNG~~: **fatta** il 2026-11-30 (`PNG-COMPRESS.md`). zlib livello 1
   con filtro UP, e RGB azzerato sui pixel trasparenti oltre 16 px dal soggetto (scelta
   dell'utente: vicino al bordo resta il colore esteso, per chi allarga la maschera).
   Stadio a 24 MP su PC A: **9,1 → 1,9 s**, file 0,54–0,74×. Da rimisurare sulla 3060
   con `RUN.ps1 -Fase2`.
3. ~~Backend senza CUDA~~: **fatto** il 2026-11-30 (`ONNX-CPU.md`). `registry.load(...,
   backend="onnx")`, `python -m removebg --backend auto|torch|onnx`, export in
   `%LOCALAPPDATA%\removebg\onnx` (`export_onnx.py install`) o `REMOVEBG_ONNX_DIR`.
   Su PC A `normale`: **80 s per foto contro 139** di PyTorch CPU. Con i default
   onnxruntime superava i 29 GB: serve l'arena spenta, e il picco resta **16,0 GB**
   contro 13,4. Aperti: la RAM, i 15 s di creazione della sessione, l'import di torch
   solo per sapere se c'e' CUDA.
   Su PC A gli export sono installati nella cartella degli export ONNX (fuori da git), con `REMOVEBG_ONNX_DIR` impostata a livello utente: il motore li usa da solo.
   Anche il `lite` paga 12,9 s di sessione, piu' della sua inferenza.
4. ~~2c, l'app C#~~: **fatta** il 2026-11-30 sul branch `fase-2c-app`, verificata a
   mano su PC A. Vedi sotto.
5. ~~Rimisurare l'avvio su una macchina con GPU~~: fatto sulla 3060 (~4 s fino al
   modello pronto). La RTX 2070 di PC B non serve più per questa domanda.

### La Fase 2c — l'app, 2026-11-30

Spec in [`docs/FASE-2C-APP.md`](../../docs/FASE-2C-APP.md). Sul branch `fase-2c-app`,
unito a `main` il 2026-11-30.

- **Motore**, tre aggiunte: `--files-from elenco.txt`, `skip <indice>` su stdin, pulizia
  del proprio `foto_cutout.png.tmp` all'inizio di ogni file; il cutout bloccato da un
  altro programma diventa un `file_error` leggibile.
- **App** in `app/` (§5): WinUI 3, unpackaged, Windows App SDK self-contained, .NET 10.
  Istanza singola: un secondo lancio si accoda nella finestra aperta ed esce con 0. Un
  motore alla volta, lotti in ordine di arrivo. Il motore sta in un Job Object
  `KILL_ON_JOB_CLOSE`. La logica è in `RemoveBackground.Core`: **92 test** verdi
  (`dotnet test app/RemoveBackground.Core.Tests`), contro un motore finto.

Build e lancio (Release x64):

    dotnet build app/RemoveBackground/RemoveBackground.csproj -c Release -p:Platform=x64
    app\RemoveBackground\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\RemoveBackground.exe --preset veloce "C:\foto\a.jpg" "C:\foto\b.jpg"

Preset `veloce|normale|massima`; in alternativa ai file, `--input-files elenco.txt`.
Python di default: `bakeoff\.venv\Scripts\python.exe`; si cambia con
`removebg.settings.json` accanto all'exe (`PythonPath`, `EngineArgs`, `LogDirectory`,
`WorkingDirectory`; chiavi sbagliate = errore, non ignorate). Non c'è una pagina di
impostazioni nell'app. Lo stderr del motore va in `logs\lotto-*.log` accanto all'exe
(gli ultimi 50 lotti), il diario dell'app in `logs\app.log`.

**Verifica a mano su PC A** (spec §7), motore vero, ONNX CPU via `REMOVEBG_ONNX_DIR`,
finestra letta e comandata con UI Automation. Tutte le prove in una cartella
`...\Temp\rb10 prova d'è più\` sotto `C:\Users\Niccolò D'Angelo\` (nome inventato, con apostrofo e accento):

| # | prova | esito |
|---|---|---|
| 1 | `veloce`, 3 foto | ✔ 3 su 3 (10, 8, 8 s; modello pronto in ~14 s), conto alla rovescia di 5 s, uscita da sola a 49 s dal lancio |
| 2 | secondo lancio `normale` con 2 foto mentre il primo lavora | il secondo processo esce con 0 in 1,9 s; una sola finestra, le 2 righe `In attesa` · `Normale` (oggi `Media`); un solo motore (launcher + interprete) per volta, mai due nei campioni ogni 0,4 s; la foto `normale` in 1 min 6 s |
| 3 | annulla su una riga in attesa e su una in corso | entrambe `Annullato`, nessun cutout né `.tmp`; il resto del lotto ✔ |
| 4 | `Annulla tutto` durante la 2ª foto di 3 | 2ª e 3ª `Annullamento…` subito, `Annullato` in 6 s; la 1ª resta ✔ |
| 5 | chiusura a metà lotto | dialogo `Interrompere il lavoro in corso?`, `Interrompi e chiudi`: uscita in 7 s, nessun `.tmp`, nessun python |
| 6 | app uccisa (`Stop-Process -Force`) durante `Scontorno` | nessun python dopo **0,4 s** (Job Object), nessun `.tmp` |
| 7 | file rotto e cutout tenuto aperto in mezzo al lotto | due righe ✖ col messaggio, le altre due ✔, la finestra resta aperta; il cutout bloccato resta intatto |
| 8 | cartella con apostrofo, accenti e spazio | ✔ (`gatto d'estate.png`, `perchè no.png`, prova 1) |

**Correzioni dopo la revisione finale** (stesso giorno, riverificate dal vero):

| # | prova | esito |
|---|---|---|
| 9 | nuovo lancio mentre una chiusura confermata aspetta il motore | la finestra non si chiude: "Sono arrivate foto nuove: riparto appena il motore si ferma…", poi elabora la foto nuova; mai due motori |
| 10 | rilancio di una foto in `Annullamento…` | nuova riga, la foto viene rifatta (prima veniva ignorata) |
| 11 | fine coda con annullate | "2 foto pronte, 1 annullata."; con tutto annullato niente conto alla rovescia |
| 12 | file rotto | `rotta.jpg: non è un'immagine leggibile` |
| 13 | "Continua" nel dialogo di chiusura a coda già finita | conto alla rovescia, 6 su 6 (era fallito 1 volta su 12 prima della correzione; causa non accertata, ora lo decide lo stato della coda e `app.log` scrive chi ferma il conto alla rovescia) |

Il motore gira con la cartella di lavoro dalle impostazioni (non eredita quella
dell'app); `test_engine.py` 6/6, `test_refine.py` 9/9.

Aperti, minori:

- Le icone ✔/✖ delle righe non arrivano a UI Automation (`FontIcon` senza peer):
  Narrator non legge `Fatto`/`Errore`.
- La stima in testata è la media delle foto fatte, senza guardare il preset: dopo una
  `veloce` da 11 s mostra `~11 s` per una `normale` che ne dura 66.
- Una riga in attesa del lotto in corso, annullata, resta `Annullamento…` finché il
  motore non ci arriva (32 s nella prova 3): è il motore che conferma.
- Una chiusura confermata su CPU con `normale` aspetta il motore fino a ~65 s, con la
  sola riga di stato a dirlo.
- Due righe dello stesso file hanno lo stesso nome per UI Automation
  (`Annulla x_cutout.png`).
- Una richiesta non valida arrivata durante una chiusura confermata la annulla
  comunque (la finestra resta aperta col solo messaggio d'errore).
- `app.log` scritto da due istanze nello stesso istante può perdere una riga.
- Un `RuntimeError` generico di una libreria (es. memoria esaurita di torch) arriva
  senza il nome del tipo; altri `OSError` rari mostrano ancora il percorso con `\\`.
- `WorkingDirectory`/`LogDirectory` relativi nelle impostazioni si risolvono rispetto
  alla cartella corrente dell'app, non a quella del file.
- GPU provata con l'app il 2026-12-01 sulla RTX 3060 (PC C, pacchetto `-App`): CUDA fp16, modello pronto in ~3,6 s; `normale` 1,5–4,6 s a foto, `veloce` 0,9–3,9 s, `massima` 2–17,6 s, `Equilibrato` 1–4 s; app, Impostazioni (Equilibrato + Solo processore) e riga d'errore ok (`bakeoff/incoming/PC_C-app-20261201-1318`).
  La RTX 2070 di PC B non è stata provata con l'app.

### La Fase 2d — impostazioni e scelta del modello, 2026-11-30

Spec in [`docs/FASE-2D-IMPOSTAZIONI.md`](../../docs/FASE-2D-IMPOSTAZIONI.md). Pagina
Impostazioni nella finestra (ingranaggio nell'intestazione). **Aperta dalla lista delle
app, l'app parte direttamente lì**; lanciata dal tasto destro con le foto mostra la coda.

- **Modello per preset** (schede `Bassa` / `Media` / `Alta`; le chiavi interne restano
  `veloce` / `normale` / `massima`), ognuno fra `Massima
  qualità` (`birefnet_hr_matting`), `Equilibrato` (`birefnet_matting`), `Veloce`
  (`birefnet_lite`), `Bordo nativo` (`ben2`). Predefiniti = `presets.py` (un test li
  confronta). Il raffinamento resta del preset.
- **Dispositivo**: `Automatico` (CUDA se c'è) o `Solo CPU`.
- **Avanzate**: Python del motore (Sfoglia, deve esistere), apri cartella dei log.
- Salvataggio immediato in `removebg.settings.json` (`Models` solo per i preset cambiati,
  `Device`), atomico; vale dal prossimo lotto. Salvare sopra un file rotto lo riscrive
  valido. Al motore arrivano `--model` e `--device cpu`: motore invariato.
- Icona nuova dell'app. Core: **121 test** verdi.

Verificata dal vero su PC A: `Media → Equilibrato` + `Solo CPU` → il motore parte con
`--model birefnet_matting --device cpu` e la foto esce; ripristino, Python inesistente,
file rotto all'avvio, lancio senza argomenti (anche ad app aperta), tema chiaro e scuro.

Aperti, minori: su CPU solo `hr_matting` e `lite` hanno l'export ONNX (gli altri girano
con PyTorch, ~2× più lenti); la barra a tempo usa i secondi del modello predefinito del
preset; `ben2` mai provato dall'app; GPU provata con l'app sulla 3060 (sopra).

Prossimo: la Fase 3 (shell extension), che legge gli stessi preset.

### La Fase 3 — menu del tasto destro, 2026-12-01

Spec in [`docs/FASE-3-MENU-CONTESTUALE.md`](../../docs/FASE-3-MENU-CONTESTUALE.md). Sul ramo
`fase-3-menu`. "Rimuovi sfondo" › Qualità bassa / media / alta (senza il modello:
lo sceglie l'utente nelle Impostazioni) / Impostazioni…, solo se tutti i file selezionati sono immagini del motore.

- **Estensione** `app/RemoveBackground.ShellExtension`: net48, SharpShell 2.7.2,
  `SharpContextMenu` + `CreateMenu` come FileConverter, assembly firmato. Un clic lancia
  un solo `RemoveBackground.exe --preset X file…` (CreateProcess senza ereditare le
  maniglie di Esplora); oltre 8000 caratteri un elenco UTF-8 in `%TEMP%\RemoveBackground\`
  con `--input-files`, cancellato dall'istanza principale dell'app appena letto.
- **Nomi e icone (fix 2)**: una sola scala di qualità, `Bassa` / `Media` / `Alta` nell'app e
  `Qualità bassa` / `media` / `alta` nel menu (i modelli e le chiavi interne non cambiano). Icone
  Fluent UI System Icons (MIT) dal `.ttf` in `Assets\Fonts\`, caricato in una `PrivateFontCollection`
  dalla cartella dell'app (l'estensione gira da una copia delle DLL in `%LOCALAPPDATA%`). Trappola:
  la mappa `.json` del repository Microsoft non combacia col `.ttf` oltre U+F0000 (`image_sparkle_20`
  è U+F0071 nel json ma U+F01F1 nel ttf): i codepoint vanno letti dalla cmap del `.ttf`. Il secondo
  `QueryContextMenu` sullo stesso oggetto ha le icone; il publish non annida più `publish\publish\`.
- **Registrazione per utente** (HKCU, niente amministratore) da `--register-shell-extension`
  / `--unregister-shell-extension` o dall'interruttore in Impostazioni › Avanzate. La CLSID
  punta a una copia in `%LOCALAPPDATA%\RemoveBackground\shell\<impronta>\`; le copie
  vecchie si tolgono quando nessun explorer.exe le tiene più. **Verificato: Esplora carica
  l'estensione .NET registrata solo in HKCU.**
- **Icone**: glifi Segoe Fluent Icons (quelli delle schede delle Impostazioni) e un'icona a
  linea con la collina verde, disegnati alla dimensione del DPI, HBITMAP PARGB32 da una
  **cache**: con le `Image` di SharpShell ogni menu aperto lasciava 20 oggetti GDI e 5 USER
  (misurato nell'harness), Esplora ne ha 10.000 in tutto.
- Test: Core **202** poi **224** (logica del menu, confronto con `LoadLenient`, registrazione su un ramo
  di registro di prova); harness COM **17** poi **27** (data object vero della shell, voci, bitmap,
  InvokeCommand verso un exe finto, percorsi lunghi oltre 8000 caratteri, niente perdite).

Trappole nuove:

18. **Un explorer.exe che ha già creato l'oggetto tiene la sua classe** anche dopo una nuova
    registrazione: le prove si fanno in una finestra nuova (su PC A ogni finestra aperta con
    `explorer.exe <cartella>` è un processo a sé, e resta vivo dopo la chiusura).
19. **Su PC A il menu classico è sempre scuro**: Nilesoft Shell, StartAllBack (DarkMagic) e
    la mod Windhawk *dark-menus* lo ridisegnano. In tema chiaro le icone (quasi nere, come da
    spec) finiscono su fondo scuro. Il registro, `ShouldAppsUseDarkMode` e il tema
    `ImmersiveStart::Menu` dicono tutti "chiaro": non c'è modo di vederlo da dentro.
    `HBMMENU_CALLBACK` non serve: i menu "immersive" di Esplora non lo disegnano.
    → Impostazioni › Avanzate › **Icone del menu**: Automatiche / Chiare / Scure
    (`"MenuIcons": "auto"|"light"|"dark"` in `removebg.settings.json`). Su PC A va "Chiare".
20. **Il CodeBase va scritto grezzo, come regasm** (`file:///C:/Users/<utente>/...`).
    Misurato con CoCreateInstance: il percorso grezzo funziona anche con spazi, apostrofi e
    `#`; quello codificato (`%20`, `%23`) fa fallire mscoree con 0x80070002. E mscoree legge
    il CodeBase della sottochiave di versione (`InprocServer32\<versione>`), non quello sopra.

Revisione 1 (stesso giorno): `dotnet publish` ora porta con sé `*.xbf`, `RemoveBackground.pri`,
`Assets\` e `shell\` (prima l'exe pubblicato moriva all'avvio con 0xC000027B); selezione letta
da CF_HDROP alla lunghezza vera e cartelle da SFGAO_FOLDER (niente accesso al disco per file
sul thread di Esplora); registrazione serializzata da un mutex; all'avvio l'app rifà da sola la
registrazione che aveva fatto lei se le DLL sono cambiate. Core **224**, harness **27**.

Revisione dei testi (2026-12-01, proposta approvata in `.superpowers/sdd/testi/proposta-testi.md`, vedi
"Testi dell'interfaccia" nella spec): tono e glossario unici in tutta l'app (niente "lotto", "motore",
CPU/GPU, "scontorno"; "Impossibile ..." al posto di "Non riesco ..."); modelli **Preciso / Equilibrato / Rapido**
e `ben2` fuori dal selettore (un `removebg.settings.json` che lo contiene vale come ogni modello non ammesso);
fine coda "Sfondo rimosso da N foto" / "Mantieni aperta"; dialogo "Interrompere la rimozione dello sfondo?";
pulsanti "Apri log" e "Apri Impostazioni"; avviso di fine coda con errori; l'exe si chiama "Rimozione sfondo".
Il motore cambia solo i testi di `file_error` e `fatal` (il dettaglio tecnico va su stderr); eventi e codici
d'uscita sono gli stessi. Suffisso dei file ancora `_cutout`. Core **233**, harness **29**.
