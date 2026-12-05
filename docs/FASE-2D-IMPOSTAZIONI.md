# Fase 2d — Impostazioni e scelta del modello

Data: 2026-11-30. Richiesta dell'utente: una pagina di impostazioni nell'app, con la
scelta del modello (STATO.md §6, "Selettore di modelli nel prodotto: deciso"; catalogo
in `bakeoff/results/MODELLI.md`) e la scelta CPU/GPU, che oggi si fanno solo a mano in
`removebg.settings.json`. In più: l'icona nuova dell'app. L'utente ha chiesto di
procedere senza domande: le scelte qui sotto sono del costruttore, motivate.

## Cosa si costruisce

### 1. Pagina "Impostazioni" nella finestra

- Un pulsante con l'icona dell'ingranaggio (`AutomationProperties.Name="Impostazioni"`)
  nell'intestazione della finestra apre la pagina; un pulsante Indietro torna alla coda.
  Stessa finestra (niente seconda finestra: istanza singola, chiusura e Job Object
  restano come sono). La coda continua a lavorare mentre la pagina è aperta.
- Solo controlli WinUI standard, tema di sistema, testi in italiano (vincoli della 2c).
- Le modifiche si salvano subito (stile Impostazioni di Windows) e valgono **dal
  prossimo lotto**: lo dice una riga fissa in cima alla pagina ("Le modifiche vengono salvate
  automaticamente. Le foto già in elaborazione proseguono con le impostazioni precedenti."). Il
  lotto in corso non cambia.

Contenuto, in quest'ordine:

**Qualità** (titolo della sezione; sotto, "Scegli il modello usato da ogni livello di qualità.") — tre righe (`Bassa`, `Media`, `Alta`: una sola scala di qualità; le chiavi interne restano `veloce`, `normale`, `massima`), ognuna con
una ComboBox dei modelli del selettore. Ogni voce: nome breve, e sotto una riga con
qualità e tempi indicativi da `MODELLI.md`.

| chiave | nome nella lista | riga sotto |
|---|---|---|
| `birefnet_hr_matting` | Preciso | Il più accurato. Circa 70 s per foto con il processore, 2 s con scheda video NVIDIA. |
| `birefnet_matting` | Equilibrato | Quasi accurato come Preciso, più veloce. Circa 27 s per foto con il processore, meno di 1 s con scheda video NVIDIA. |
| `birefnet_lite` | Rapido | Per anteprime e PC poco potenti. Circa 17 s per foto con il processore, 2 s con scheda video NVIDIA. |

I nomi non contengono parole di qualità (Bassa/Media/Alta sono un'altra scala). Sotto `Alta` la
riga mette in testa: "Con rifinitura alpha matting dei bordi." (prima della descrizione del modello,
perché Alta e Media usano di solito lo stesso modello).
Il tempo con scheda video di `Rapido` (2 s) è la somma degli stadi misurati in `StageProgress`.

**`ben2` ("Bordo nativo") non è più nel selettore.** Il motore lo conosce ancora
(`removebg/registry.py`), ma in `removebg.settings.json` un `Models` che lo contiene vale come
qualunque altro modello non ammesso: la lettura stretta (`Load`, avvio di un lotto) dà
l'errore delle impostazioni ("modello non disponibile per la qualità Media: ben2"), la lettura
indulgente (`LoadLenient`, pagina Impostazioni) e il salvataggio lo scartano e usano il
predefinito, e il primo salvataggio dalla pagina riscrive il file valido.

Predefiniti = quelli di oggi in `removebg/presets.py` (`veloce`→`birefnet_lite`,
`normale`→`birefnet_hr_matting`, `massima`→`birefnet_hr_matting`): nessun cambio di
comportamento finché l'utente non tocca niente. Il raffinamento resta legato al preset
(`massima` = `cf`), non si sceglie qui. Esclusi dal selettore, come da `MODELLI.md`:
`birefnet_hr`, `rmbg2` (CC BY-NC), `birefnet_dynamic`, `inspyrenet`, `birefnet_general`
(mai provato).

Nessuna nota su onnxruntime / export ONNX / PyTorch nella pagina (tolta: è gergo, e quale
backend si usa lo sceglie il motore).

**Prestazioni** — "Accelerazione hardware": `Automatica (consigliato)` / `Solo processore`. Niente
"Solo GPU": forzare CUDA dove non c'è dà solo un errore fatale, e `Automatica` la usa già quando
c'è. `Solo processore` serve per una scheda video che non si vuole usare (STATO.md §4 trappola 17).

**Avanzate** — "Python per l'elaborazione" (descrizione: "Il file python.exe che elabora le foto.
Modificalo solo se l'hai spostato o reinstallato."): casella di testo + `Sfoglia…` (FileOpenPicker
`.exe`); se il file non esiste la modifica non si salva e un InfoBar lo dice ("Impossibile trovare
<percorso>. Python non è stato cambiato."; con la casella vuota "Indica il percorso di python.exe.").
"Log di diagnostica" con `Apri cartella` apre `LogDirectory` in Esplora risorse senza processo figlio
(ruling R6 della 2c: `SHOpenFolderAndSelectItems` o equivalente shell, mai
`Process.Start("explorer.exe")`).

**Ripristina le impostazioni predefinite** in fondo (qualità e scheda video; Python, menu e colore
delle icone non cambiano, e la descrizione lo dice).

Il titolo dell'avviso della pagina dipende dal caso: "Impostazione non salvata" solo per gli errori
di salvataggio; "Impossibile aggiungere/rimuovere «Rimuovi sfondo» a/da Esplora file", "Impossibile
aprire «Sfoglia»", "Impossibile aprire la cartella dei log" per gli altri.

### 2. Dove si salva

Lo stesso `removebg.settings.json` accanto all'exe, con due chiavi in più:

```json
{ "Models": { "veloce": "birefnet_lite", "normale": "birefnet_matting" }, "Device": "cpu" }
```

- `Models`: solo i preset cambiati rispetto al predefinito (assente = predefinito).
  Valori ammessi: le quattro chiavi del selettore; un valore diverso è un errore di
  impostazioni, come oggi le chiavi sbagliate.
- `Device`: `auto` (predefinito) o `cpu`.
- Il salvataggio riscrive il file con tutte le chiavi che c'erano (`PythonPath`,
  `EngineArgs`, `LogDirectory`, `WorkingDirectory`) intatte, in modo atomico (`.tmp` +
  replace). Un file con errori all'avvio: la pagina mostra i valori predefiniti e un
  salvataggio lo sovrascrive (l'errore resta visibile nell'InfoBar delle impostazioni
  finché non si salva).

### 3. Come arriva al motore

Contratto del motore invariato (cambia solo per aggiunta, e qui non cambia affatto):
`EngineRunner` aggiunge `--model <chiave>` quando il preset del lotto ha un modello
diverso dal predefinito, e `--device cpu` quando `Device` è `cpu`. Il motore li accetta
già (`--model` esiste, nascosto). Le impostazioni si rileggono all'avvio di ogni lotto,
non a ogni avvio dell'app.

La tabella dei predefiniti in C# deve coincidere con `removebg/presets.py`: un test Core
legge `presets.py` e la confronta.

La barra a tempo (ruling R11) usa i secondi misurati per preset: con un modello diverso
può essere ottimista o pessimista, sempre limitata al 90% dello stadio. Accettato.

### 4. Icona

`C:\Users\<utente>\Pictures\Icons\Custom\Remove Background.ico` (6 formati)
sostituisce `app/RemoveBackground/Assets/AppIcon.ico`: exe, finestra e barra delle
applicazioni.

## Fuori

- Scelta del modello al lancio (menu contestuale): arriva con la Fase 3, che leggerà gli
  stessi preset.
- Preset predefinito: il preset arriva sempre dalla riga di comando.
- Export ONNX di altri modelli; pagina di impostazioni per il raffinamento.
- Impostazioni per utente in `%LOCALAPPDATA%`: resta il file accanto all'exe finché non
  c'è un installer (Fase 5).

## Verifica

- Test Core: lettura/scrittura delle chiavi nuove (valori errati, chiavi preservate,
  scrittura atomica), argomenti passati al motore per ogni combinazione, tabella
  predefiniti = `presets.py`. Suite esistenti verdi (Core, `test_engine.py`,
  `test_refine.py`).
- Dal vero su PC A: cambiare `Media` → `Equilibrato` e `Solo CPU` nella pagina, lanciare
  un lotto `normale`: nel log del lotto / evento `start` il modello è
  `birefnet_matting` e il device `cpu`; la foto esce. Ripristina predefiniti → file
  senza `Models`/`Device`. Python inesistente → InfoBar, file non toccato. Screenshot
  della pagina in tema scuro e chiaro, e dell'icona in barra delle applicazioni.
