# Fase 2c — l'app: design

Scritto il 2026-11-30 con l'utente. Le decisioni marcate *(utente)* sono sue; quelle
marcate *(scelta del design)* sono proposte fatte durante la conversazione o scelte
tecniche, correggibili. Il punto di ripartenza generale resta
[`bakeoff/results/STATO.md`](../bakeoff/results/STATO.md).

> **Stato, 2026-11-30: costruita** sul branch `fase-2c-app`, unito a `main` il 2026-11-30 (motore in `removebg/`,
> app in `app/`, 92 test sul Core). Le 8 prove a mano di §7 sono passate su PC A con il
> motore vero; esiti, comandi per lanciarla e quattro punti minori aperti (messaggio
> del file rotto grezzo, icone ✔/✖ invisibili a UI Automation, stima in testata che
> ignora il preset, `Annullamento…` lungo su una riga in attesa) in `STATO.md` §7.

## 1. Cos'è e perché

Un'app Windows che fa da faccia al motore `python -m removebg`, come FileConverter fa
da faccia a ffmpeg. L'utente seleziona foto in Explorer, sceglie un preset dal menu
contestuale (la shell extension è la Fase 3), e l'app mostra una riga per foto con
l'avanzamento finché i cutout `foto_cutout.png` sono pronti accanto agli originali.
Poi l'utente **usa le foto**: l'app non deve fare altro che portarlo lì *(utente)*.

Più avanti (Fase 4) la stessa app ospiterà la schermata in cui si sceglie quale
soggetto scontornare, prima che il lotto parta. Finché quel modello non c'è, **la
finestra fa solo avanzamento** *(utente)*.

### Obiettivi

- Lanciata con un preset e N file, mostra l'avanzamento per file e produce i cutout.
- Una sola finestra: selezioni successive si accodano *(utente, opzione A)*.
- RAM occupata solo mentre si lavora: un solo motore alla volta, che esce a fine lotto.
- Si toglie di mezzo quando ha finito.

### Non obiettivi (di questa fase)

- La shell extension (Fase 3): qui l'app si lancia da riga di comando.
- La selezione del soggetto (Fase 4), ma l'app non deve renderla difficile.
- L'installer (Fase 5) e l'impacchettamento di Python.
- Anteprime, confronto prima/dopo, editing del risultato.
- Scelta del preset dentro la finestra: il preset arriva dal menu *(decisione Fase 2,
  `presets.py`: "i tre preset del menu contestuale")*.

### Anti-obiettivi (fallimento anche se "funziona")

- **Due motori vivi insieme.** Con `hr_matting` su CPU un motore occupa 16 GB
  (`ONNX-CPU.md`): due selezioni ravvicinate su PC A (32 GB) lo saturerebbero.
- **File parziali o corrotti** accanto agli originali, anche chiudendo l'app a metà.
- **Un motore orfano** che resta in memoria dopo che l'app è stata chiusa o è morta.
- Un'app che resta aperta e chiede attenzione quando è andato tutto bene.

## 2. Vincoli

- **Il contratto del motore è fissato** (docstring di `removebg/__main__.py`): una riga
  JSON ASCII per evento su stdout, `cancel` su stdin, codici d'uscita 0/1/2. Eventi:
  `start`, `model_loading`, `model_ready`, `file_start`, `progress` (stage, fraction,
  eta_s), `file_done`, `file_error`, `file_cancelled`, `done`, `fatal`.
- **stdin del motore deve essere una pipe** (non la console): è così che legge `cancel`
  senza bloccarsi (STATO.md §4, trappola 16). Se la pipe si chiude, il motore annulla
  ed esce: è la garanzia contro i motori orfani.
- Output: `foto_cutout.png` accanto all'originale, **sovrascritto** in modo atomico
  (lo fa il motore) *(decisione Fase 2)*.
- Se il motore muore, errore **senza ritentare** *(decisione Fase 2)*.
- Backend: il motore sceglie da sé (`--backend auto`: CUDA → PyTorch; senza →
  onnxruntime se c'è l'export). L'app non se ne occupa; eredita l'ambiente, incluso
  `REMOVEBG_ONNX_DIR`.
- Tempi realistici per foto: da ~2 s (`veloce`, CUDA) a ~80 s (`normale`, CPU) e oltre
  200 s (`massima` con `cf` nel caso peggiore). Avvio del motore 4–16 s.
- Macchine: PC A (CPU, P620 inutilizzabile), PC B / PC C (RTX 3060) (CUDA).
- File pesanti su D:, nel progetto *(preferenza dell'utente)*.

## 3. Approcci considerati

| | pro | contro |
|---|---|---|
| WPF su .NET 10 | maturo, stessa famiglia di FileConverter, era previsto per la Fase 4 | aspetto meno "Windows 11" di serie |
| **WinUI 3 (Windows App SDK) su .NET 10** | aspetto nativo Windows 11, Mica, controlli Fluent; istanza singola e redirect dell'attivazione già nell'SDK | runtime del Windows App SDK da portarsi dietro (si risolve con il self-contained); strumenti meno maturi |
| WinForms | il più rapido per una lista di barre | scomodo proprio per la schermata di selezione della Fase 4 |

**Scelto: WinUI 3** *(utente)*. Conseguenza: anche la Fase 4 sarà WinUI 3 (il README
è aggiornato).

## 4. Architettura

### 4.1 Pacchetto e avvio *(scelta del design)*

- **Unpackaged**, `.exe` diretto, con **Windows App SDK self-contained**: niente
  runtime da installare a parte. Motivi: la shell extension della Fase 3 lancia un
  `.exe` come fa FileConverter, la Fase 5 prevede un installer (WiX, poi Inno Setup), e si verifica da
  riga di comando.
- .NET 10 (LTS, già installato: SDK 10.0.404). Template di partenza `dotnet new winui`
  con l'opzione unpackaged.
- Il progetto vive in `app/` nella radice del repository.

### 4.2 Riga di comando dell'app

```
RemoveBackground.exe --preset veloce|normale|massima <file> [<file> ...]
RemoveBackground.exe --preset normale --input-files <elenco.txt>
```

`--input-files` (un percorso per riga, UTF-8) è la via per selezioni lunghe, come fa
FileConverter oltre gli 8000 caratteri. Chi crea il file elenco (la shell extension)
lo cancella; l'app lo legge subito all'avvio.

### 4.3 Istanza singola e coda *(utente: opzione A; meccanismo: scelta del design)*

- All'avvio: `AppInstance.FindOrRegisterForKey("RemoveBackground")`. Se esiste già
  un'istanza, `RedirectActivationToAsync` le passa l'attivazione (con la riga di
  comando) e il nuovo processo esce subito, senza aprire finestre.
- L'istanza principale, sull'evento `Activated`, analizza gli argomenti e **accoda un
  nuovo lotto** (preset + file). Le righe compaiono in fondo, "In attesa".
- Un file già in coda o in lavorazione con lo stesso preset non si riaccoda.
- **Stesso file, preset diverso** *(scelta del design)*: tutti i preset scrivono lo
  stesso `foto_cutout.png`, quindi vince l'ultima richiesta. Se la riga vecchia è
  ancora in attesa, viene tolta dalla coda; se è già in lavorazione o finita, la nuova
  si accoda e alla fine sovrascrive, come previsto dalla decisione della Fase 2.

### 4.4 I lotti e il motore

- Un **lotto** = un preset + i file di una selezione. I lotti si eseguono **uno alla
  volta**, nell'ordine in cui sono arrivati. **Mai due motori vivi insieme.**
- Ogni lotto è un processo `python -m removebg --preset P --files-from <elenco>`,
  con stdin/stdout/stderr rediretti e nessuna finestra console. Un lotto in coda
  ripaga il caricamento del modello (4–16 s): accettato in cambio di un contratto
  invariato e di RAM che non si somma *(scelta del design)*.
- **Python e cartella di lavoro** da un file di impostazioni accanto all'exe (per ora
  il venv del progetto: `bakeoff\.venv\Scripts\python.exe`).
  Se il percorso non esiste, il lotto va in errore con un messaggio che lo dice.
- stderr del motore finisce in un log per lotto (cartella `logs\` accanto all'exe, gli
  ultimi N lotti), utile per capire un `fatal` o un crash.

### 4.5 Tre aggiunte al motore *(scelta del design)*

Additive: i comandi e le opzioni di oggi restano validi.

0. **Pulizia del `.tmp`**: all'inizio di ogni file il motore cancella un
   `foto_cutout.png.tmp` rimasto da un'esecuzione uccisa (§5.1).
1. **`--files-from <percorso>`**: legge i file da un elenco (un percorso per riga,
   UTF-8), per non dipendere dal limite di lunghezza della riga di comando. L'app lo
   usa sempre.
2. **`skip <indice>` su stdin**: salta un solo file del lotto. Se è in corso, si ferma
   al primo punto utile come con `cancel` (nessun file parziale) ed emette
   `file_cancelled`; se non è ancora iniziato, lo emette quando lo raggiunge. Il resto
   del lotto prosegue. `cancel` resta "ferma il file in corso e tutti i successivi".

Entrambe vanno nel docstring-contratto e in `bakeoff/test_engine.py`.

### 4.6 Stati di una riga

`In attesa` → (`Preparazione in corso…` per il lotto) → in lavorazione con lo stadio
(`load` = Apertura, `inference` = Rimozione sfondo, `refine` = Rifinitura bordi,
`foreground` = Correzione colori, `save` = Salvataggio) → **Pronta** ✔ | **Non riuscita** ✖ +
messaggio | **`Annullata`**. (Testi rivisti con il glossario di FASE-3, "Testi dell'interfaccia".)

## 5. La finestra

```
 Rimozione sfondo                       3 di 5 · circa 2 min rimanenti   [Annulla tutto]
 ─────────────────────────────────────────────────────────────────────────────────────
 ritratto_cutout.png                                                ✔
   da ritratto.jpg · Media · pronta in 1 min 20 s
 gatto_cutout.png                      Rifinitura bordi  ███████░░░  [✕]
   da gatto.jpg · Alta · circa 40 s rimanenti
 cane_cutout.png                          In attesa                 [✕]
   da cane.jpg · Alta
 ─────────────────────────────────────────────────────────────────────────────────────
 Preparazione in corso… La prima foto richiede qualche secondo in più.
```

- **Riga per file** (come FileConverter): nome di uscita in grassetto; sotto il file
  d'origine, il preset e il tempo impiegato o rimanente; a destra lo stadio, la barra
  e un pulsante annulla che a fine lavoro diventa ✔ o ✖. Il messaggio d'errore del
  motore compare nella riga.
- **Barra** *(scelta del design)*: il motore dà una frazione vera solo dentro `cf`
  (con `eta_s`). Negli altri stadi la barra avanza **per stadi pesati sui tempi
  misurati** (`batch_timing_*.json`), così non resta immobile per un minuto
  d'inferenza su CPU. Il tempo rimanente per riga si mostra solo quando il motore dà
  `eta_s`; quello in testata (lotto/coda) dopo la prima foto finita, come media delle
  foto fatte × foto rimaste.
- **Preparazione in corso**: stato del lotto (il modello si carica), in una riga di stato
  in basso, non attribuito alla prima foto.
- **Doppio clic** su una riga finita: apre Explorer con il cutout selezionato
  *(scelta del design)*.
- **Annulla su una riga** → `skip <indice>`. **Annulla tutto** → `cancel` al lotto in
  corso e svuota la coda.
- Controlli WinUI standard (`ListView`, `ProgressBar`, `InfoBar` per gli errori di
  lotto), tema chiaro/scuro di sistema, sfondo Mica. Niente controlli su misura.

### 5.1 Fine e chiusura *(scelta del design)*

- **Tutto riuscito** (coda vuota, nessun errore): conto alla rovescia visibile di
  qualche secondo e chiusura; un clic nella finestra lo ferma.
- **Almeno un errore**: la finestra resta aperta.
- **Chiusura con lavoro in corso**: chiede conferma; se confermata, `cancel` al motore,
  attesa della sua uscita (il motore garantisce niente file parziali), poi chiusura.
- **Se l'app muore**: il motore va legato all'app con un Job Object Windows
  (`KILL_ON_JOB_CLOSE`), così nessun processo figlio sopravvive all'app, nemmeno un
  motore bloccato. Il prezzo è che un'uccisione durante `save` può lasciare un
  `foto_cutout.png.tmp`; il cutout vero non è mai a metà, perché nasce solo dalla
  rinomina atomica. Per non lasciare residui, **il motore cancella il proprio `.tmp`
  rimasto quando inizia un file** *(scelta del design: niente uscita "gentile" con
  periodo di grazia, che richiederebbe un sorvegliante esterno)*.
- **L'annullamento non è istantaneo**: `cancel` e `skip` agiscono fra uno stadio e
  l'altro (o fra due tile di `cf`). Su CPU l'inferenza di `normale` dura circa un
  minuto, quindi la riga mostra "Annullamento…" finché il motore non conferma.

## 5.2 Pensando alla Fase 4

La selezione del soggetto userà con ogni probabilità un modello (il README elenca
SAM 2.1 come motore di selezione): l'app dovrà far analizzare la foto, aspettare la
scelta dell'utente e solo dopo scontornare. È un motore diverso da quello di oggi, che
va in una direzione sola e esce a fine lotto. Per ora basta che il lotto, nell'app,
sia una macchina a stati estendibile con uno stato "in attesa dell'utente"; il
protocollo per quel dialogo si progetta nella Fase 4.

## 6. Errori

| caso | cosa vede l'utente |
|---|---|
| `file_error` | la riga in ✖ con il messaggio; il lotto prosegue |
| `fatal` (es. modello non disponibile), uscita 2 | tutte le righe ancora aperte del lotto in ✖ con il testo breve "Non elaborata. Il motivo è indicato in alto."; `InfoBar` "Elaborazione non riuscita" con il messaggio del motore e il pulsante "Apri log"; si passa al lotto successivo |
| il motore muore (uscita senza `done`) | come `fatal`, con "L'elaborazione si è interrotta in modo imprevisto. Dettagli nel log." e il pulsante "Apri log"; nessun nuovo tentativo |
| Python non trovato | il lotto in errore: "Impossibile avviare l'elaborazione: Python non trovato in <percorso>. Controlla il percorso in Impostazioni > Avanzate." |

A fine coda con errori sulle righe la finestra resta aperta e un avviso dice "N foto non riuscite" /
"Le altre M sono pronte." (nessun messaggio se nessuna è pronta; il motivo sta su ogni riga)

## 7. Come si verifica

- **Motore**: `test_engine.py` copre `--files-from`, `skip` (salto di un file in
  corso e di uno in attesa: nessun parziale, il resto del lotto completato) e la
  pulizia di un `.tmp` lasciato da un'esecuzione precedente.
- **App**: lettura del flusso di eventi verificata contro un motore finto (uno script
  che emette una sequenza di eventi registrata, inclusi `fatal` e uscita brusca),
  senza caricare modelli.
- **A mano, sull'app vera**: un lotto `veloce` su 3 foto; un secondo lancio mentre il
  primo lavora (deve accodarsi nella stessa finestra, con un solo `python.exe` vivo);
  annulla su una riga; annulla tutto; chiusura a metà (nessun `.tmp` né cutout
  parziale, nessun processo residuo); file rotto in mezzo al lotto.
- La skill `winui-app`: build e avvio verificato con una finestra vera, non solo
  l'uscita del processo.

## 8. Lasciato a chi costruisce

- Struttura interna (MVVM o meno), nomi delle classi, come si legge stdout in modo
  asincrono.
- Pesi esatti degli stadi per la barra, e quanti secondi dura il conto alla rovescia.
- Formato del file di impostazioni e numero di log conservati.
- Come si disegna il ✔/✖ (icone Fluent di sistema).
