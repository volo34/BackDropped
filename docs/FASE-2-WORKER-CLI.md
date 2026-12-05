# Fase 2 — worker persistente + CLI: il piano

> **Aggiornamento 2026-10-09: le decisioni sono prese e l'architettura è cambiata.**
>
> - **Niente worker persistente.** L'utente vuole la RAM occupata solo mentre si
>   lavora. E la misura (`bakeoff/results/STARTUP-PROFILE.md`) ha ridimensionato il
>   numero che lo giustificava: a cache del disco calda l'avvio costa **10–11,5 s**,
>   non 56. Su PC A il costo vero è l'inferenza su CPU (138 s per foto con
>   `hr_matting`).
> - **Architettura alla FileConverter**: un'app **C#** (D7) con una barra per file
>   (D3) lancia il motore Python come FileConverter lancia ffmpeg. Un processo per
>   lotto, che esce alla fine.
> - D1: niente named pipe, perché non c'è un processo residente; bastano stdin e
>   stdout del processo figlio. D4: JSON, una riga per evento. D5: tre preset.
>   D6: `foto_cutout.png` accanto all'originale, **sovrascritto** in modo atomico.
>   D8: se il motore muore, errore **senza ritentare**.
> - **Fatto**: 2a (pacchetto `removebg/`) e 2b (motore `python -m removebg`, con il
>   contratto nel docstring di `removebg/__main__.py` e i test in
>   `bakeoff/test_engine.py`).
> - **Prossimo**: la GPU di PC A (ONNX + DirectML per `hr_matting`), poi 2c (l'app C#).
>
> Il resto del documento è il piano originale di agosto, lasciato com'era: le
> raccomandazioni su D1–D8 qui sotto non sono più quelle in vigore.

Scritto il 2026-08-06, alla chiusura della Fase 1. **Questo è un piano, non un
progetto approvato**: le decisioni marcate come tali sono dell'utente e non sono state
prese. Il resto sono fatti misurati.

Leggi prima [`bakeoff/results/STATO.md`](../bakeoff/results/STATO.md), che è il punto di
ripartenza generale, e [`CF-PROFILE.md`](../bakeoff/results/CF-PROFILE.md) per il
raffinamento.

---

## 1. Il numero che giustifica il worker

Misurato oggi su PC A (CPU), pesi già in cache HuggingFace, cioè il caso
migliore e non il primo avvio:

| | costo |
|---|---|
| `import torch` | **9,2 s** |
| primo `registry.load` nel processo (`birefnet_matting`) | **46,7 s** |
| secondo `registry.load` nello stesso processo (`birefnet_lite`) | **1,3 s** |

I 45 s di differenza sono **costo di processo, non di modello**: il primo caricamento
paga l'inizializzazione che il secondo trova già fatta. Quindi:

> **Un avvio a freddo costa ~56 s prima di elaborare un pixel.**

Su una foto la cui elaborazione completa costa 10–40 s, l'avvio è **più caro del
lavoro**. È tutta la ragion d'essere della Fase 2. Con un worker caldo, la seconda foto
in poi paga solo inferenza + raffinamento.

**Da rimisurare su PC B (RTX 2070)**: lì l'inferenza è 87× più veloce ma il caricamento
probabilmente no, quindi il rapporto avvio/lavoro peggiora ancora.

## 2. Cosa esiste già, e cosa manca

**Esiste e funziona** (in `bakeoff/`, validato dalla Fase 0 e 1):

- `refine.py` — la pipeline: trimap, raffinamento `cf` con **fusione delle finestre**,
  **stima del tempo** (`progress`) e **annullamento** (`should_cancel` → `CfCancelled`),
  foreground estimation, scrittura PNG 16 bit con EXIF/ICC.
- `registry.py` — 9 modelli dietro un'unica `predict()`, più `pick_device()` che sceglie
  device e precisione spiegando il perché.
- `metrics.py`, `test_refine.py` (8 gruppi), e il banco di prova.

**Non esiste niente del prodotto.** Fuori da `bakeoff/` ci sono solo `README.md`,
`.gitignore` e gli script che impacchettano il banco di prova.

**Nota importante**: `refine.py` e `registry.py` vivono dentro il banco di prova e sono
importati come moduli piatti (`import refine`). Il prodotto non può dipendere da una
cartella di esperimenti.

## 3. La decomposizione che consiglio

«Worker + CLI» è più di un pezzo. Consiglio di spezzarlo, perché così si ottiene un
prodotto usabile prima e il worker diventa **un'ottimizzazione misurabile contro una
linea di base**, che è il metodo che ha funzionato in tutta la Fase 1.

| | cosa | perché in quest'ordine |
|---|---|---|
| **2a** | Estrarre la pipeline in un pacchetto vero (`removebg/`), con `refine`/`registry`/`metrics` come moduli. Il banco di prova lo importa invece di duplicarlo. | Senza questo, ogni cosa dopo dipende da `bakeoff/`. È refactoring puro: `test_refine.py` deve restare verde senza modifiche di sostanza. |
| **2b** | CLI **a colpo singolo**, senza worker: `removebg foto.jpg` fa tutto e scrive il PNG. | Chiude il percorso end-to-end del prodotto e dà la **linea di base dei 56 s** contro cui misurare il worker. Utile da subito da riga di comando. |
| **2c** | Worker persistente + IPC, e la CLI che lo usa se c'è e ricade su 2b se non c'è. | Ora è un'ottimizzazione con un numero da battere, non un atto di fede. |
| **2d** | Impacchettamento (eseguibile, pesi, primo avvio). | Serve solo quando c'è qualcosa da installare, cioè per la Fase 3. |

Se 2a–2b bastano per l'uso quotidiano da riga di comando, 2c si può anche rimandare — ma
la shell extension della Fase 3 lo richiede: nessuno accetta 56 s di attesa da un menu
contestuale.

## 4. Le decisioni aperte

Nessuna di queste è presa. Per ognuna do la mia raccomandazione e il motivo.

**D1 — Trasporto fra CLI e worker.**
Consiglio **named pipe** (`\\.\pipe\removebg`). È il meccanismo IPC nativo di Windows,
non apre porte di rete, ha ACL per utente, e SharpShell in C# lo parla senza dipendenze.
Le alternative: socket su `127.0.0.1` (semplice in Python, ma apre una porta e va scelta
o negoziata) e coda su file (robusta e banale, ma il polling mal si sposa con
l'avanzamento in tempo reale).

**D2 — Ciclo di vita del worker.**
Consiglio **avvio su richiesta con timeout di inattività** (es. 10 minuti): la prima
invocazione lo accende, le successive lo trovano caldo, e dopo un po' libera i 4–12 GB
di RAM. Le alternative: servizio Windows (sempre residente, 12,4 GB su CPU sono troppi)
o avvio manuale (scomodo da un menu contestuale).

**D3 — Un'invocazione per N file, o N invocazioni.**
Consiglio **una invocazione con N file**: Explorer passa la selezione multipla in un
colpo, il worker fa la coda, e l'avanzamento è per lotto. Con N invocazioni servirebbe
sincronizzarle fra loro.

**D4 — Che cosa espone la CLI come contratto.**
Consiglio **JSON su stdout, una riga per evento** (`{"event":"progress","done":3,...}`),
perché la Fase 3 in C# e la Fase 4 in WPF devono leggerlo senza fare parsing di testo
libero. Le trappole di PowerShell in `STATO.md` §4 nascono tutte da testo libero letto
male.

**D5 — Preset, e quanti.**
`STATO.md` §1 dice che `cf` è **una scelta percettiva**, e la Fase 1 ha mostrato che può
costare 213 s. Consiglio **tre**: `veloce` (`birefnet_lite`, refine `none`),
`normale` (modello per profilo hardware, refine `none`), `massima qualità` (modello
migliore, refine `cf`), con il tempo stimato mostrato prima di partire.

**D6 — Dove finisce il file, e cosa succede se esiste già.**
Consiglio **accanto all'originale**, suffisso `_cutout.png`, e **mai sovrascrivere senza
chiedere**: aggiungere `_2`. Una shell extension che sovrascrive silenziosamente è un
modo per perdere lavoro altrui.

**D7 — Linguaggio della CLI.**
Consiglio **Python**, lo stesso processo del worker: riusa tutto e non aggiunge un
confine. La Fase 3 in C# invocherà l'eseguibile o parlerà direttamente alla pipe.

**D8 — Che cosa fa il worker se muore a metà lavoro.**
Consiglio che la CLI **rilevi la pipe caduta e ricada sul percorso a colpo singolo**,
dicendolo. Un cutout lento è meglio di nessun cutout.

## 5. Che cosa deve essere vero alla fine (verifica)

Non basta «funziona»:

1. `test_refine.py` verde, 8 gruppi, **senza modifiche di sostanza** dopo il refactoring
   di 2a. Se serve cambiarli, il refactoring ha cambiato il comportamento.
2. Il PNG prodotto dalla CLI è **identico bit per bit** a quello prodotto dal banco di
   prova con la stessa configurazione. La qualità in questo progetto è deterministica:
   se differisce, qualcosa si è rotto.
3. **La linea di base misurata**: tempo a freddo della CLI 2b, per una foto e per dieci.
4. **Il guadagno del worker misurato** contro quella linea, non stimato.
5. Annullamento: interrompere a metà **non lascia file parziali** sul disco.
6. Due invocazioni contemporanee non si pestano.
7. Metadati: EXIF e ICC sopravvivono, e la profondità resta 16 bit (trappola #5).

## 6. Le trappole che valgono per questa fase

Da `STATO.md` §4, quelle che mordono qui:

- **PowerShell 5.1**: gli `.ps1` devono restare **ASCII puro**; `$Args` è una variabile
  automatica e non si usa come parametro; con `$ErrorActionPreference = "Stop"` un
  `2>&1` su un eseguibile nativo trasforma ogni riga di stderr in errore terminante
  anche a exit code 0.
- **Pillow non sa scrivere RGBA a 16 bit**: i chunk `iCCP` ed `eXIf` si scrivono a mano
  (`_inject_png_metadata`). Non «semplificare» quel codice.
- **`opencv-python` e `opencv-contrib-python` si escludono**: serve la variante
  `contrib` per `cv2.ximgproc`.
- E la lezione della Fase 1: **misurare prima di ottimizzare**. Il worker esiste per i
  56 s misurati, non perché «un processo persistente è più veloce».

## 7. Cosa NON è in questa fase

Selezione dei soggetti (Fase 4), shell extension (Fase 3), installer (Fase 5). E le tre
cose ancora aperte su `cf`: banda derivata dalla morbidezza dell'alpha grezzo, pyamg al
posto di `ichol`, `birefnet_hr_matting` sulle 16 foto Pexels.
