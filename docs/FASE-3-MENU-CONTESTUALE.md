# Fase 3 — Menu del tasto destro (shell extension)

Data: 2026-12-01. Approccio scelto dall'utente: come FileConverter (letto dal suo codice,
v2.2.0): SharpShell 2.7.2, .NET Framework 4.8, `SharpContextMenu` (IContextMenu
classico). Su Windows 11 sta sotto "Mostra altre opzioni" (accettato, STATO §6).

## Cosa fa

Su una selezione di immagini in Esplora risorse:

```
[icona] Rimuovi sfondo                  >
           [⚡] Qualità bassa
           [▣] Qualità media
           [✦] Qualità alta
           ─────────────
           [⚙] Impostazioni…
```

- Compare solo se **tutti** i file selezionati sono immagini gestite dal motore
  (`.jpg .jpeg .png .webp .bmp .tif .tiff` — da confermare con ciò che `load_image`
  accetta). Con cartelle o altri file nella selezione: niente voce.
- Le voci dei preset sono solo `Qualità bassa`, `Qualità media`, `Qualità alta`, senza il
  modello fra parentesi: il modello di ogni preset lo sceglie l'utente nella pagina
  Impostazioni. L'estensione legge `removebg.settings.json` accanto all'exe solo per la chiave
  `MenuIcons` (colore delle icone; file assente o rotto = predefinito).
- Clic su un preset: lancia `RemoveBackground.exe --preset <chiave> "<f1>" "<f2>" …` in
  un solo processo. Oltre 8000 caratteri di riga di comando: elenco UTF-8 in un file
  temporaneo e `--input-files <file>` (l'app lo supporta dalla 2c; chi cancella il file:
  vedi "Da decidere al costruttore"). L'app a istanza singola accoda nella finestra aperta.
- "Impostazioni…" lancia l'exe senza argomenti (apre la pagina Impostazioni).
- L'estensione non fa altro lavoro dentro Esplora risorse: niente rete, niente Python,
  nessuna eccezione che esca dai metodi COM (ogni errore si ingoia e si scrive nel log).

## Icone

Stile dello screenshot dell'utente (menu Windows 11 scuro con icone a linea): glifi
**Fluent UI System Icons** di Microsoft (MIT, `fonts/FluentSystemIcons-Regular.ttf` incluso in
`app/RemoveBackground/Assets/Fonts/` con la licenza; fallback Segoe Fluent Icons se il file manca),
caricati dal file senza installarli (`PrivateFontCollection`) e disegnati a runtime in bitmap con
alfa, alla dimensione dei menu per il DPI corrente, colore dal tema delle app
(`AppsUseLightTheme`: bianco su scuro, quasi nero su chiaro). Stessi glifi delle schede
della pagina Impostazioni (Bassa = `flash`, Media = `image`, Alta = `image_sparkle`; ingranaggio `settings` per
Impostazioni; variante 20_regular. Attenzione: i codepoint si leggono dalla cmap del .ttf, non da
`FluentSystemIcons-Regular.json`, che per i glifi oltre U+F0000 non combacia: `image_sparkle_20` è
U+F01F1 nel .ttf). Per "Rimuovi sfondo": un'icona a linea monocroma con l'unico accento
verde (#3FB950 o simile al verde dell'icona dell'app), coerente con `Remove Background.ico`.
Bitmap 32 bpp premoltiplicate come i menu Win32 richiedono (`HBMMENU`/`hbmpItem`): niente
sfondo nero o bordi frastagliati.

## Registrazione

- **Per utente**, senza amministratore: `HKCU\Software\Classes\CLSID\{guid}`
  (InprocServer32 = mscoree.dll, Assembly, Class, CodeBase, RuntimeVersion v4.0.30319,
  ThreadingModel Both) e il gestore `ContextMenuHandlers` per le estensioni immagine sotto
  `HKCU\Software\Classes\SystemFileAssociations\<ext>\shellex`. L'installer per macchina è
  la Fase 5.
- La fa l'app: `RemoveBackground.exe --register-shell-extension` /
  `--unregister-shell-extension`, e un interruttore **"Mostra «Rimuovi sfondo» in Esplora file"**
  nella pagina Impostazioni (nuova scheda nella sezione esistente più adatta, stile delle
  altre). Stato dell'interruttore = registrazione presente e che punta a questa DLL.
- Esplora risorse tiene bloccata la DLL caricata: la registrazione punta a una **copia**
  della DLL con nome versionato (es. in `%LOCALAPPDATA%\RemoveBackground\shell\<hash>\`),
  così una ricompilazione o un aggiornamento non falliscono; le copie vecchie si puliscono
  quando non sono più bloccate.
- Dopo (de)registrazione: `SHChangeNotify(SHCNE_ASSOCCHANGED)`. Niente riavvio di Esplora
  risorse fatto dall'app.

## Testi dell'interfaccia

Revisione dei testi (proposta in `.superpowers/sdd/testi/proposta-testi.md`, approvata, applicata a
tutta l'app). Tono: frasi brevi e attive, del "tu" con l'imperativo, "Impossibile …" al posto di
"Non riesco a …", cosa è successo + perché + cosa fare con il dettaglio tecnico in coda dopo
"Dettagli:", sentence case, "circa 2 min" e non "~2 min", "tra" e non "fra".

Glossario: **lotto** e **motore** non compaiono nell'interfaccia ("elaborazione", "le foto");
**qualità** Bassa/Media/Alta (nel menu "Qualità bassa/media/alta"); **modello** solo nelle
Impostazioni, con i nomi Preciso/Equilibrato/Rapido (il modello `ben2` esce dal selettore);
il verbo è **rimuovere lo sfondo**, la foto è **pronta** (mai "Fatto"); **rifinitura dei bordi**;
**processore** e **scheda video NVIDIA** (mai CPU/GPU/CUDA); onnxruntime, ONNX e PyTorch solo nel
log; **Annulla** toglie foto dalla coda, **Interrompi** ferma tutto per chiudere.
**Accelerazione hardware** è il nome dell'impostazione (Impostazioni > Prestazioni) e della pagina
dell'installer; la scheda fisica resta **scheda video NVIDIA** ("Nessuna scheda video NVIDIA
trovata", "Supporto scheda video NVIDIA"). I messaggi d'errore mostrati all'utente non riportano
mai il testo di un'eccezione: una frase in italiano e **"Dettagli nel log."** (il testo tecnico lo
scrive l'app nel suo log). Messaggi di una frase: "Errore nel file di configurazione.", "File non
trovato.", "Accesso al file negato." (revisione dei testi, Fase 5 T6).
Il suffisso dei file resta `_cutout`.

Punti che la proposta lasciava da decidere, e come sono stati risolti:

- Fine coda: opzione A della proposta. Titolo "Sfondo rimosso da N foto", messaggio "Le nuove
  immagini sono nella stessa cartella degli originali. La finestra si chiuderà tra 5 secondi."
  (dopo la revisione T6: "Le immagini sono nella cartella degli originali. Chiusura tra 5 secondi.")
  (con le annullate in apertura: "1 foto annullata."), pulsante "Mantieni aperta".
- Dialogo di chiusura: opzione A. "Interrompere la rimozione dello sfondo?" con "Interrompi e
  chiudi" / "Continua elaborazione".
- Fine coda con errori sulle righe (F5): la finestra resta aperta e compare un avviso giallo
  "N foto non riuscite" / "Le altre M sono pronte." (vuoto se nessuna è pronta); non
  compare se un errore di elaborazione o di impostazioni è già in vista.
- Errore fatale su tutte le righe (E39): sulle righe "Non elaborata. Il motivo è indicato in
  alto."; il testo completo solo nell'avviso "Elaborazione non riuscita", con il pulsante "Apri
  log" (apre il file con il programma predefinito tramite la shell; se non c'è, lo mostra in
  Esplora file; mai un processo figlio).
- Impostazioni illeggibili (E2): l'avviso ha anche il pulsante "Apri Impostazioni".
- Tempo con scheda video di "Rapido": 2 s (somma degli stadi misurati).
- Errori del motore: `file_error` con una frase per le cause note (file mancante, accesso negato,
  non è un'immagine, cutout aperto altrove) e "Memoria insufficiente per questa foto…" per
  `MemoryError`; `fatal` con "Impossibile preparare la qualità Media: i file necessari mancano o
  sono danneggiati. Dettagli nel log." (rete: "Impossibile scaricare i file necessari…"; componenti
  ONNX mancanti: "Mancano dei file dell'app. Reinstalla l'app."). Il dettaglio tecnico va su stderr
  (cioè nel log). Struttura degli eventi, nomi e codici d'uscita invariati.
- A riga di comando: `--preset` mostra "veloce (Bassa), normale (Media), massima (Alta)".
- Gli ID dei nomi accessibili seguono il testo visibile (Accelerazione hardware, Colore delle icone del
  menu, Percorso di python.exe, ...). Le opzioni "Colore delle icone" sono Automatico (segue il
  tema) / Chiare (per menu scuri) / Scure (per menu chiari): più corto della proposta, perché il
  testo lungo stringeva la descrizione nella finestra piccola.
- L'exe si presenta come "Rimozione sfondo" (`AssemblyTitle`/`Product`) in Gestione attività e in
  "Apri con"; il file resta `RemoveBackground.exe`.

## Fuori

Menu di primo livello di Windows 11 (IExplorerCommand + pacchetto sparse firmato);
installer; selezione dei soggetti (Fase 4).

## Verifica

- Test automatici senza Esplora risorse: un harness che crea l'oggetto COM, chiama
  `IShellExtInit.Initialize` con un data object di file (immagini, misti, molti file con
  percorsi lunghi oltre 8000 caratteri, apostrofi/accenti/spazi), `QueryContextMenu` su un
  HMENU e legge voci, testi e bitmap, poi `InvokeCommand` verso un exe finto che registra
  gli argomenti ricevuti. Registrazione/deregistrazione su un ramo di registro di prova o
  verificata e ripulita.
- Dal vero su PC A: interruttore acceso → in Esplora risorse, selezione di 3 foto,
  Shift+F10 (menu classico) → screenshot del menu in tema scuro e chiaro (icone nitide,
  testi senza modello fra parentesi); "Qualità media" → l'app parte con le 3 foto; "Impostazioni…" →
  pagina Impostazioni; selezione con un .txt → niente voce; interruttore spento → voce
  sparita. Suite esistenti verdi.
