# Catalogo dei modelli — cosa fa ognuno, cosa costa, cosa manca

Per il selettore nel prodotto. Diviso per **compito**, perché sono compiti diversi e
non alternative fra cui scegliere: nella pipeline finale se ne usano due o tre
insieme.

---

## Compito 1 — Cutout automatico: "isola il soggetto saliente"

Una passata, un alpha. **Nessun prompt, nessun controllo su quale soggetto.**
Verificato: dati due soggetti sovrapposti, `birefnet_matting` li prende **entrambi**
fusi in un unico alpha.

Tutti misurati sulle due macchine. `bordo-MAE` più basso = meglio.

| modello | bordo-MAE | Grad | CPU 6c | RTX 2070 | RAM picco | licenza |
|---|---|---|---|---|---|---|
| **`birefnet_hr_matting`** 2048² | **0,0506** | **8,2** | 140,5 s | **1,61 s** | 12,4 / 4,1 GB | MIT |
| `birefnet_hr` 2048² | 0,0648 | 12,7 | 135,7 s | 1,46 s | 12,4 GB | MIT |
| `birefnet_matting` 1024² | 0,0649 | 11,8 | 26,8 s | 0,60 s | 5,7 GB | MIT |
| `birefnet_lite` 1024² | 0,0810 | 15,1 | 16,9 s | 0,37 s | ~4 GB | MIT |
| `rmbg2` 1024² | 0,0823 | 15,4 | 27,7 s | 0,58 s | 5,8 GB | **CC BY-NC** |
| `ben2` risoluzione nativa | 0,1141 | 30,9 | 13,5 s | 0,83 s | 5,8 GB | MIT |

**Cosa metterei nel selettore, e perché**

- **`birefnet_hr_matting` — "Massima qualità".** Il migliore su tutto. Su GPU è
  anche il default sensato (1,6 s). Su CPU è un'azione esplicita, non un default.
- **`birefnet_matting` — "Equilibrato".** 28% peggiore a 1/5 del costo su CPU. Il
  default per le macchine senza GPU.
- **`birefnet_lite` — "Veloce".** Swin-T. Per anteprime e per macchine deboli.
- **`ben2` — caso speciale.** Il peggiore in qualità, ma è l'unico che produce
  l'alpha **già a risoluzione nativa**: banda incerta 1,7% contro il 6% degli altri.
  Se il raffinamento resta costoso, BEN2 è l'unico che ne ha meno bisogno. Vale
  tenerlo per quello, non per la qualità.

**Cosa lascerei fuori**

- **`birefnet_hr`** (non-matting): pareggia il modello a 1024² costando 5× il tempo.
  Nessuna ragione di esistere nel selettore.
- **`rmbg2`**: perde contro un MIT, è più lento, ed è CC BY-NC. L'unica ragione per
  tenerlo è che il vantaggio rivendicato da BRIA era su *scene complesse* e PPM-100
  sono solo ritratti — quindi su foto di prodotto o scene affollate potrebbe
  ribaltarsi. **Da riverificare su un test set non-ritratto prima di scartarlo.**

**Non ancora provati, ma nel registro**

- `birefnet_general` (1024², MIT) — il baseline SOTA generico, mai eseguito.
- ~~`birefnet_dynamic`~~ — **provato e scartato.** Vedi
  [`DYNAMIC-BAKEOFF.md`](DYNAMIC-BAKEOFF.md). A 2304² perde contro
  `birefnet_hr_matting`@2048 su bordo-MAE (2 foto su 3) e su Grad (3 su 3), e perde
  anche con `cf` sopra. Il motivo è un confondimento che si vede solo misurando:
  ha **`soft_alpha=False`**, non è addestrato per il matting — stessa classe di
  `birefnet_hr`. Il test pulito della sola risoluzione è il modello contro sé stesso,
  e lì il bordo-MAE **peggiora in modo monotono** al crescere della risoluzione su 2
  foto su 3: terza conferma che la risoluzione da sola non paga, la prima misurata
  dentro un solo modello. In più **16,3 GB di picco** a 2304 contro 12,4 di
  `hr_matting`: fuori portata per una macchina da 16 GB.
- `inspyrenet` (MIT) — solo come pavimento di confronto, non SOTA. Richiede
  `transparent-background`, che va in conflitto con `opencv-contrib-python`.

---

## Compito 2 — Selezione del soggetto: "quale, di questi"

Nessuno di questi è stato eseguito. Servono per la schermata di scelta.

### Livello 0 — Componenti connesse. Costo zero.

Non è un modello: prendi l'alpha del cutout, lo dividi in componenti connesse, ogni
componente diventa un soggetto cliccabile.

- **Pro**: gratis, zero download, zero tempo, nessuna dipendenza.
- **Contro**: se i soggetti si toccano o si sovrappongono danno **una sola**
  componente e non puoi separarli. Sulla scena di prova con due ellissi sovrapposte
  fallirebbe.
- **Verdetto**: da implementare sempre, come primo tentativo. Copre il caso facile,
  che è probabilmente la maggioranza.

### Livello 1 — SAM 2.1. Apache-2.0.

Prompt: **click e box**. Nessun testo.

- Encoder `hiera-tiny/small/base+/large`; export ONNX collaudati e di terze parti
  (`vietanhdev/segment-anything-2.1-onnx-models`).
- **Il pattern d'uso è quello che lo rende praticabile**: encode dell'immagine
  **una volta sola** all'apertura della finestra (~1–2 s su CPU, frazioni su GPU),
  poi ogni click passa solo per il decoder → ~50 ms. L'interfaccia resta reattiva.
- Produce maschere **grossolane**, non alpha fine. Va composto col matting.
- **Verdetto: è il motore di default per la selezione.** Leggero, licenza pulita,
  ONNX pronto.

### Livello 2 — SAM 3. SAM License (uso commerciale ok; vietato militare/armi/ITAR).

Aggiunge i **prompt testuali open-vocabulary** ("la persona col cappello") e la
proposta automatica di tutti i soggetti.

- Encoder 446M par. @1008². ONNX **3,2 GB fp32** oppure build **INT8 ~900 MB**.
- **8–10 GB VRAM in fp16** → sulla 2070 da 8 GB è al limite; serve la INT8 o
  l'encoder su CPU.
- Il dato sulla qualità della INT8 (0,9495 vs 0,9471) viene da un test di terze
  parti su una singola immagine: **da verificare, non da citare come fatto.**
- **Verdetto**: pacchetto opzionale scaricabile, per chi vuole i prompt testuali.
  Non nel default: 1–3 GB per una comodità.

### Livello 3 — EfficientSAM3. CC BY-SA.

~90M par., 90% più piccolo di SAM 3, pesi rilasciati.

- **Export ONNX non ancora disponibile** (giugno 2026).
- **Verdetto**: da rivalutare. Se esce l'ONNX, sostituisce SAM 3 nel pacchetto
  opzionale.

---

## Compito 3 — Matting guidato da prompt: i due compiti in un modello

### SDMatte. MIT. ICCV 2025, vivo Camera Research.

Prende un prompt (punti, box, maschera) e produce **direttamente l'alpha fine**.
Innestato su Stable Diffusion v2, singolo forward pass deterministico.

- **Architetturalmente è la risposta "giusta"**: elimina il problema di comporre una
  maschera grossolana con un alpha fine.
- Pesante: VAE + UNet di SD-v2. Richiede il clone del repo e ~5 GB di pesi.
- **Non eseguito mai.** Su CPU non è praticabile; sulla 2070 da 8 GB diventa
  plausibile, cosa che prima non era.
- **Verdetto**: l'esperimento più interessante per il profilo hardware alto, e il
  più costoso da mettere in piedi. Da fare **dopo** che la pipeline base funziona.

### SAM2Matting / SAMA (2026)

Segment + matte unificato. **Da verificare se i pesi sono pubblici** — non l'ho
controllato.

---

## Come si compongono, e la sottigliezza che va gestita nell'interfaccia

```
   foto
    |
    +--> [cutout]  birefnet_hr_matting  ->  alpha fine di TUTTO il saliente
    |
    +--> [selezione]  componenti connesse, o SAM 2.1  ->  quale regione vuoi
                                |
                                v
                    alpha finale = alpha fine mascherato sulla regione scelta
                                |
                                v
                    raffinamento (cf) + foreground estimation -> PNG 16 bit
```

**La sottigliezza**: dove due soggetti si toccano, il confine **non è un bordo vero
dell'immagine** ma un taglio arbitrario. Lì la qualità del matting non vuol dire
niente e nessun modello può indovinare cosa vuoi. Va gestito nell'interfaccia — per
esempio permettendo di correggere il taglio a mano — non sperando che un modello lo
risolva.

**L'alternativa** è SDMatte, che fa i due passi in uno e quindi il problema non si
pone. È il motivo per cui vale provarlo, nonostante il peso.

---

## Riassunto operativo per il selettore

| voce nel selettore | modello | quando |
|---|---|---|
| Massima qualità | `birefnet_hr_matting` | default su GPU; azione esplicita su CPU |
| Equilibrato | `birefnet_matting` | default su CPU |
| Veloce | `birefnet_lite` | anteprime, macchine deboli |
| Banda minima | `ben2` | se il raffinamento resta costoso |
| ~~scartato~~ | ~~`birefnet_dynamic`~~ | provato: peggiore e piu' affamato di RAM |
| *(da verificare su non-ritratti)* | `rmbg2` | scene complesse, prodotti |

| selezione soggetti | quando |
|---|---|
| Componenti connesse | sempre, primo tentativo, gratis |
| SAM 2.1 | quando i soggetti si toccano |
| SAM 3 (opzionale) | quando vuoi descrivere a parole |
| SDMatte (opzionale, alto) | quando vuoi prompt **e** alpha fine in un colpo |
