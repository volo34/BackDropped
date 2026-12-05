# Fase 5 — Installer, versioni pubblicate e build automatica

Stato: **progetto approvato** dall'utente il 2026-12-01; da verificare con il prototipo (rischio 1). Data: 2026-12-01. Nome dell'app
(installer, cartelle, titolo, exe): **BackDropped**.

## Perché

Oggi l'app funziona solo su questo PC: cerca Python in un percorso di sviluppo
(`EngineSettings.DefaultPythonPath`), salva impostazioni e log accanto all'exe e il menu
del tasto destro si registra a mano. Per chiunque altro serve un installer che porti
tutto il necessario, e un modo per pubblicare versioni. Richiesta dell'utente: poter
installare **sia la parte CPU sia la parte GPU** e scegliere dalle Impostazioni.

## Obiettivi / non obiettivi

- Installazione **per utente, senza amministratore** (come il menu, che sta in `HKCU`).
- Funziona **offline** dopo l'installazione per la parte CPU (i modelli si scaricano
  dalla sezione Modelli, come in Fase 2e).
- Supporto NVIDIA **opzionale** e aggiungibile/rimovibile anche dopo.
- Versioni pubblicate su GitHub Releases da una build automatica, ripetibile.
- Non obiettivi ora: firma del codice (costa; SmartScreen avviserà), aggiornamento
  automatico dell'app (solo un avviso "c'è una versione nuova"), winget/Store,
  installazione per tutti gli utenti.

## Approcci considerati

1. **Installer con Python e dipendenze CPU già dentro** (scelto). L'installer porta
   l'app, Python "embeddable" ufficiale e le librerie CPU già installate in una
   cartella (`runtime\`), preparate in fase di build. Nessun `pip` sul PC dell'utente
   per la parte CPU: installazione prevedibile e offline. ~350–450 MB scaricati,
   ~1,2 GB installati.
2. Installer piccolo che scarica Python e le librerie al primo avvio. Download più
   leggero, ma ogni installazione dipende da PyPI in quel momento (versioni che
   cambiano, rete aziendale, proxy): più fragile.
3. Motore congelato in un exe (PyInstaller/Nuitka). Niente Python visibile, ma torch e
   il codice remoto di BiRefNet (`trust_remote_code`) si congelano male; debug difficile.

## Progetto

### Struttura installata

```
%LOCALAPPDATA%\Programs\BackDropped\
  app\            l'app WinUI (.NET self-contained, Windows App SDK framework-dependent dalla Fase 5b), con shell\ e removebg\catalogo.json
  runtime\
    python\       Python 3.13 embeddable x64 (3.13.17, build\python-embed.json) (ufficiale, hash verificato in build)
    cpu\          site-packages CPU: torch CPU, onnxruntime, opencv-contrib, numpy, … (versioni bloccate)
    gpu\          (opzionale) torch CUDA cu126 + torchvision: messo PRIMA di cpu\ nel sys.path
  engine\         il pacchetto removebg
%LOCALAPPDATA%\BackDropped\
  impostazioni.json   (oggi removebg.settings.json accanto all'exe)
  logs\               (oggi accanto all'exe)
  catalogo\           (già così dalla Fase 2e)
```

- L'app trova Python e motore **relativi all'exe** (`..\runtime\python\python.exe`,
  `..\engine`), non più il percorso di sviluppo. In sviluppo (nessun `runtime\` accanto)
  resta il comportamento di oggi. `PythonPath` nelle impostazioni resta come override.
- Il percorso dei moduli si passa al motore con un file `._pth` di Python embeddable
  (`python312._pth`: `..\..\engine`, `..\gpu` se presente, `..\cpu`), non con variabili
  d'ambiente: niente `-P` da aggirare, niente PYTHONPATH ereditato.
- Impostazioni e log in `%LOCALAPPDATA%\BackDropped`: la cartella del programma può essere
  sostituita da un aggiornamento. Al primo avvio dopo l'aggiornamento si migra un
  `removebg.settings.json` trovato accanto all'exe.

### Supporto scheda video NVIDIA

- **Nell'installer**: casella "Supporto scheda video NVIDIA (scarica circa 2,5 GB)",
  selezionata di default solo se c'è una NVIDIA con ≥ 6 GB (controllo in custom action;
  senza NVIDIA la casella è disattivata con la spiegazione). L'installer non scarica:
  segna la scelta e l'app fa il download al primo avvio, con barra e annullamento
  (stessa UI dei modelli). Prima partono le foto arrivate col lancio (dal menu): il download
  (pip in `runtime\gpu.tmp`, che nessun motore vede) gira accanto alle foto, che intanto vanno
  col processore, anche quelle aggiunte durante il download. Solo lo scambio `gpu.tmp` → `gpu`
  vuole il motore fermo: va nella coda dei comandi e parte appena finiscono le foto in corso.
- **Nelle Impostazioni → Prestazioni**: scheda "Supporto scheda video NVIDIA" con stato
  (Installato · 2,4 GB / Non installato) e Installa / Rimuovi. Il download usa `pip
  install --target runtime\gpu --require-hashes -r gpu-requirements.lock` con il pip del
  runtime, versioni e hash **bloccati** nel repo (niente "ultima versione").
- La voce "Accelerazione hardware" (Automatico / Solo processore) resta; in più, solo se il
  supporto NVIDIA è installato, "Usa la scheda anche se ha poca memoria" con l'avviso
  sul calore (PC A: Quadro P620, STATO §4 trappola 17). Il motore riceve
  `--device cuda --forza-gpu` e salta la soglia di 6 GB di `pick_device`.

### Installer (Inno Setup)

Prima un MSI con WiX v5 (provato tutto in T5b), poi, il 2026-12-02, un Setup di
**Inno Setup 6.7** (`installer\BackDropped.iss`, `build\costruisci-setup.ps1`). Perché:
- **tema scuro**: con `WizardStyle=modern dynamic` le pagine, i messaggi e il
  disinstallatore seguono il tema chiaro o scuro di Windows; i dialoghi di Windows
  Installer restano grigi e vecchi;
- **un solo file**, `BackDropped-Setup-X.Y.Z.exe`, che si lancia con un doppio clic;
- **niente azioni .NET**: il rilevamento della NVIDIA, i comandi dell'app e la pulizia
  sono codice Pascal dentro il Setup, senza l'host DTF/SfxCA (che in T5 aveva
  un'architettura sbagliata e faceva fallire tutte le azioni in silenzio).
Si perde l'MSI per la distribuzione aziendale (GPO, Intune, `msiexec`): fuori dagli
obiettivi (installazione per utente, niente installazione per tutti gli utenti).

- Setup **per utente** (`PrivilegesRequired=lowest`), x64, cartella fissa
  `%LOCALAPPDATA%\Programs\BackDropped` (niente pagina della cartella), voce in "App
  installate" (nome, editore, versione, icona), collegamento nel menu Start ("BackDropped"
  → apre le Impostazioni, come il lancio senza argomenti). Identità in
  `installer\identita.iss` (anche il GUID `AppId` di Inno, che non cambia mai), testi in
  `installer\testi.iss` (inglese e italiano, secondo la lingua di Windows; inglese per le altre), immagini (dall'icona dell'app) in `installer\immagini\`.
- Pagine: Benvenuto → **Accelerazione hardware** (casella "Supporto scheda video NVIDIA", spuntata
  solo con una NVIDIA da almeno 6 GB e mai in un aggiornamento; spenta senza NVIDIA) →
  Pronto. Da riga di comando `/SUPPORTO_NVIDIA=0|1` (anche con `/VERYSILENT`).
- Dopo l'installazione `BackDropped.exe --register-shell-extension` (nascosto, al massimo
  60 s; un errore va solo nel log del Setup, `%TEMP%\Setup Log *.txt`).
- **Aggiornamento**: il Setup nuovo si installa sopra (stesso `AppId`, una sola voce in
  "App installate"); prima di copiare toglie `app\`, `engine\` e `runtime\` tranne
  `runtime\gpu` (il supporto NVIDIA resta); il menu del tasto destro resta registrato e
  alla fine passa all'exe nuovo. Versione più vecchia di quella installata: si ferma.
  Stessa versione: reinstalla. App aperta: la pagina "Preparazione" propone di chiuderla
  (Restart Manager).
- **Aggiornamento annullato o fallito a metà**: Inno non ha la transazione dell'MSI. I file
  vecchi di `app\`, `engine\` e `runtime\` sono già stati tolti, quindi l'app non parte finché
  non si rilancia il Setup (che rimette tutto). Se invece si disinstalla in quello stato, manca
  `BackDropped.exe` e il menu del tasto destro non si può togliere: resta registrato (e senza
  effetto) finché non si reinstalla e si disinstalla di nuovo. Il disinstallatore lo scrive nel
  log e non cancella da sé le chiavi del menu: sono dell'app, e lo stesso CLSID può servire a
  un'altra copia (per esempio la build di sviluppo).
- **Disinstallazione**: `--unregister-shell-extension`, poi una domanda (eliminare anche
  impostazioni e modelli scaricati? predefinito No; in silenzio solo con
  `/DISINSTALLA_DATI=1`), con Sì `--disinstalla-dati --con-modelli`; alla fine via quello
  che resta in `%LOCALAPPDATA%\Programs\BackDropped` (runtime\gpu, cache, log), senza mai
  entrare in junction o link.
- Compressione lzma2 solida (`lzma2/ultra64`, 4 thread): Setup 0.1.1 di ~275 MB in ~3-4
  minuti di compilazione (~313 MB prima della Fase 5b; l'MSI era ~380 MB in ~12 minuti); le
  altre misure sono in `build\costruisci-setup.ps1`.
- Prerequisiti Microsoft: vedi la sezione qui sotto (Fase 5b).

### Prerequisiti Microsoft (Fase 5b, 2026-12-02)

**Perché.** BackDropped è GPL-3.0. Fino alla 0.1.x il Setup ridistribuiva componenti Microsoft
non liberi: il Windows App SDK dentro l'app (self-contained) e le DLL del Visual C++
Redistributable accanto a Python. Decisione dell'utente: non ridistribuirli più. Il Setup controlla
se ci sono e, solo se mancano, li scarica **da Microsoft** e li installa; diventano componenti di
sistema, come vuole l'eccezione «System Libraries» della GPL. Per i pochi file Microsoft che
viaggiano comunque con l'app (bootstrapper e proiezioni .NET, `msvcp140-<hash>` di numpy/llvmlite)
c'è un permesso aggiuntivo esplicito (GPL §7) in `LICENSE-EXCEPTION.md`, installato come
`app\LICENSE-EXCEPTION.txt`; `LICENSE` resta il testo intatto della GPL-3.0 (così GitHub la
riconosce).

- **App framework-dependent** (`WindowsAppSDKSelfContained=false`): WinUI 3 e il resto del Windows
  App SDK arrivano dal Windows App Runtime installato (pacchetti MSIX per l'utente). Il bootstrap
  si fa a mano in `Program.Main` (`WindowsRuntimeBootstrap`), dopo i comandi del Setup
  (`--register-shell-extension`, `--disinstalla-dati`...), che così funzionano anche senza runtime;
  se il runtime manca o è incompleto l'app **si ripara da sola** (Fase 5c, vedi «Runtime mancante
  all'avvio» qui sotto); l'hr del bootstrapper e la versione di Windows vanno in `app.log`. Niente
  dialogo inglese del bootstrapper e niente pagina web di Microsoft (opzioni
  `InitializeOptions.None`). Passano dal bootstrap l'avvio senza argomenti (Impostazioni) e quello
  dal menu del tasto destro (coda); non ci passano `--register-shell-extension`,
  `--unregister-shell-extension` e `--disinstalla-dati`. Nelle build Debug
  `BACKDROPPED_PROVA_RUNTIME_MANCANTE=1` fa chiedere al bootstrap un 2.7.65535.0 che non esiste,
  per provare la riparazione senza disinstallare niente (dopo l'installer il bootstrap fallisce
  ancora: si vede anche il messaggio d'errore). In `app\` restano solo le
  proiezioni .NET e il bootstrapper (`Microsoft.WindowsAppRuntime.Bootstrap*.dll`), che un'app framework-dependent deve avere; le
  DLL native che il pacchetto NuGet mette comunque (Windows ML, onnxruntime, DirectML, WebView2)
  e che l'app non usa si tolgono nel `.csproj`. `app\` passa da ~240 MB a ~123 MB.
- **Windows App Runtime 2.7** (`build\windows-app-runtime.json`): il Setup cerca per l'utente,
  con `GetPackagesByPackageFamily`, i pacchetti x64 del runtime (Fase 5c, dopo la prova su un PC
  Windows 10 vero):
  - **framework** e **Main**, versione ≥ 2.7.0.0: servono sempre;
  - **DDLM** (Dynamic Dependency Lifetime Manager, famiglia
    `Microsoft.WinAppRuntime.DDLM.2.7.0.0-x6_8wekyb3d8bbwe`, versione ≥ 2.7.0.0): serve dove il
    bootstrapper lo usa per tenere in uso il framework. La regola è quella del bootstrapper
    (sorgenti del Windows App SDK, `MddBootstrap.cpp` e `MddWin11.h`): con un runtime ≥ 1.7 usa le
    dipendenze dinamiche di Windows solo se `kernelbase.dll` esporta `TryCreatePackageDependency2`,
    cioè da **Windows 11 24H2** (build 26100); su Windows 10 e su Windows 11 21H2-23H2 vuole il
    DDLM. Il Setup fa lo stesso controllo dell'export. Senza DDLM il bootstrap fallisce
    (`0x80670016`, visto su una VM Windows 10 21H2 togliendo solo il DDLM) anche se framework e
    Main ci sono: è il caso di un runtime arrivato da
    un'altra app o dallo Store, che porta framework, Main e Singleton ma non il DDLM (lo mette
    solo l'installer). Era la causa (confermata dalla prova A sulla VM Windows 10 21H2) della prova su Windows 10 fallita con il Setup
    0.1.1: il Setup controllava solo framework e Main, saltava l'installer e l'app non partiva;
  - **Singleton** (`MicrosoftCorporationII.WinAppRuntime.Singleton`, versione ≥ 8002.7.0.0):
    serve solo a notifiche push e notifiche dell'app, che BackDropped non usa. Se manca si esegue
    lo stesso l'installer (Microsoft consiglia di installare sempre tutti i pacchetti), ma non
    ferma il Setup.

  Se manca qualcosa scarica `WindowsAppRuntimeInstall-x64.exe` (~120 MB, URL con versione,
  sha256) e lo esegue con `--quiet`, per l'utente, senza amministratore. Senza `--force`
  (chiuderebbe le altre app che usano il runtime): con pacchetti già presenti, anche più nuovi,
  l'installer aggiunge solo quelli che mancano. Poi **ricontrolla** i pacchetti: se ne manca
  ancora uno che serve («Dopo l'installazione manca ancora una parte di Windows App Runtime.
  Dettagli nel log.») si ferma prima di copiare i file, in silenzio con il codice 7. Il log del
  Setup elenca ogni pacchetto trovato, l'esito per framework, Main, DDLM (e se serve) e
  Singleton e la build di Windows. Il DDLM ha la versione nel nome della famiglia: un DDLM di
  un'altra release (per esempio 2.8) non serve a questa app, perché il bootstrapper per una
  richiesta 2.7 cerca solo il DDLM della release 2.7 (`MddBootstrap.cpp`); quindi manca davvero e
  l'installer 2.7 serve.
  Versioni minime e famiglie stanno nel `.json` e `costruisci-setup.ps1` le confronta con
  `WindowsAppSDK-VersionInfo.json` del pacchetto NuGet usato dal publish: aggiornando il NuGet
  senza il `.json` la build si ferma.
- **Runtime mancante all'avvio** (Fase 5c, caso raro: runtime tolto dopo l'installazione, per
  esempio il DDLM). L'app non rimanda al Setup: `WindowsRuntimeBootstrap` (app) con
  `RuntimeRepair` e `RuntimeRepairTexts` (Core, frasi in un posto solo) e `RuntimeRepairDialogs`
  (dialoghi Win32 TaskDialog, Common Controls 6 dichiarato in `app.manifest`; se non si caricano,
  MessageBox).
  - Dialogo «Manca un componente di Windows. Installarlo ora?» con **Installa** e **Chiudi**
    (Chiudi, Esc o la X: l'app esce con codice 1 come prima).
  - Installa: scarica `WindowsAppRuntimeInstall-x64.exe` dallo **stesso URL con lo sha256** di
    `build\windows-app-runtime.json`, che è incorporato nella DLL del Core alla build
    (`RuntimeInstallerInfo`; un test lo confronta col file): una fonte sola per Setup e app. Il
    file va in `%LOCALAPPDATA%\BackDropped\cache\runtime-tmp\<id>`, si apre in sola lettura con
    condivisione solo in lettura **prima** dello sha256 e resta aperto fino alla fine
    dell'installer (stessa difesa del Setup), poi si esegue con `--quiet`, per l'utente, senza
    elevazione e senza `--force`; alla fine la cartella si cancella (e con lei i resti di
    tentativi interrotti). Finestra di avanzamento: «Download del componente…» con la
    percentuale e **Annulla**, poi «Installazione del componente…» con la barra continua e Annulla
    spento (l'installer di Microsoft non si interrompe a metà).
  - Dopo l'installer il bootstrap si **ritenta nello stesso processo**, non con un riavvio:
    il bootstrapper fissa il suo stato e il conto delle inizializzazioni solo a fine riuscita
    (`MddBootstrap.cpp`), quindi dopo un fallimento il secondo tentativo riparte da capo; e la
    richiesta (elenco dei file del menu, ordine dei lanci) resta quella del processo, senza
    ricostruire una riga di comando. Se riesce l'app prosegue normalmente.
  - Errori (dettagli sempre in `app.log`: hr, URL, sha256, codice d'uscita, eccezione):
    rete assente (nome non risolto, connessione rifiutata o interrotta, rete irraggiungibile,
    tempo scaduto, 60 s senza dati: gli stessi casi dei codici WinHTTP del Setup) → «Serve una
    connessione a Internet.»; HTTP non riuscito, TLS, sha256 diverso, file oltre 512 MB →
    «Download non riuscito. Riprova più tardi.»; installer con codice ≠ 0, non avviabile, o
    bootstrap che fallisce ancora → «Installazione non riuscita. Dettagli nel log.». Ogni
    messaggio ha solo **Chiudi** e l'app esce con 1.
  - **Più istanze insieme** (per esempio più clic sul menu prima che l'app sia pronta): l'istanza
    singola (`AppInstance`) esiste solo dopo il bootstrap, quindi la riparazione ha un mutex suo
    (`Local\BackDropped.RiparazioneRuntime`). Chi lo prende subito mostra il dialogo; le altre
    aspettano senza finestre, poi ritentano il bootstrap: se riesce proseguono (e passano la
    richiesta all'istanza principale come sempre), altrimenti escono in silenzio con 1. Chi prende
    il mutex subito ritenta comunque il bootstrap prima di chiedere (un'altra istanza può averlo
    appena riparato).
- **Visual C++ Redistributable x64 ≥ 14.44** (`build\vc-redist.json`): il Setup legge
  `HKLM\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64` (vista a 64 bit,
  `Installed` = 1 e `Major.Minor.Bld.Rbld`). Se manca scarica `vc_redist.x64.exe` (~18 MB) e lo
  esegue con `/install /quiet /norestart` chiedendo il permesso di amministratore (verbo `runas`):
  UAC rifiutata → messaggio e stop; codici 0 e 1638 ok, 3010 ok con riavvio proposto alla fine.
  Python embeddable non porta più le sue `vcruntime140*.dll`: usa quelle di System32. Restano
  solo le copie con nome cambiato che numpy e llvmlite hanno dentro le loro ruote (delvewheel).
- **Quando**: il controllo all'avvio del Setup; la pagina «Pronto» elenca i componenti da
  scaricare; cliccando Installa il Setup scarica (pagina di download, sha256 verificato),
  installa prima il Redistributable (UAC) e poi il runtime, ricontrolla, e solo allora copia i
  file. Qualsiasi errore (niente rete: «Serve una connessione a Internet per scaricare i
  componenti Microsoft mancanti.», UAC rifiutata, codice d'errore) ferma il Setup sulla pagina
  «Preparazione», prima di copiare qualunque file; «Indietro» riporta a «Pronto» per riprovare.
- **In silenzio** (`/VERYSILENT`): si tenta lo stesso (download e installazione; per il
  Redistributable compare l'UAC, a meno che il Setup non giri già come amministratore). Scelta:
  chi lancia in silenzio vuole l'app installata, e un Setup che esce subito senza provare
  costringerebbe a installare i prerequisiti a mano. Se non si può, codice d'uscita 7 e motivo nel
  log. Nessun parametro per saltare i prerequisiti: la CI non installa il Setup.
- **Integrità prima dell'esecuzione**: Inno verifica lo sha256 al download; poi, prima di
  eseguire ciascun installer, il Setup lo apre bloccato (`TFileStream`, `fmOpenRead or
  fmShareDenyWrite`: gli altri possono solo leggerlo, non scriverlo, rinominarlo o cancellarlo),
  ricalcola lo sha256 sul file aperto e lo tiene aperto finché il processo non finisce, anche
  durante l'UAC e anche se l'UAC viene rifiutata. Così nessun processo dell'utente può sostituire
  il file in `{tmp}` fra il controllo e l'esecuzione elevata. Rischio residuo, accettato: una DLL
  piantata accanto all'installer nella cartella `{tmp}` (è dell'utente: per scriverci bisogna già
  girare come l'utente).
- **Build**: `costruisci-setup.ps1` riscarica gli installer (in `build\out\scaricati`) e
  ricontrolla sha256, firma Microsoft e dimensione, così un URL morto si vede alla build; si
  ferma se nel pacchetto compaiono DLL del runtime C++ o binari del Windows App SDK.
  `prepara-runtime.ps1` non usa più WiX e verifica il motore con il Redistributable del PC di
  build. `-ProvaPrerequisiti` costruisce un Setup di sviluppo che scarica ma non installa mai i
  prerequisiti, per provare le pagine e i messaggi, con sei interruttori:
  - `/FINGI_MANCANTI=1`: i due prerequisiti risultano mancanti;
  - `/FINGI_DDLM=1`: come su Windows 10 con framework e Main già presenti ma senza DDLM (il DDLM
    serve e manca): «Pronto» propone solo il runtime. Uno di questi due serve ai quattro sotto;
  - `/FINGI_SENZA_RETE=1`: scarica da un indirizzo che non esiste («Serve una connessione...»);
  - `/FINGI_HTTP_ERRORE=1`: scarica da un indirizzo di Microsoft che risponde 404 (messaggio
    generico del download);
  - `/FINGI_HASH_ERRATO=1`: si aspetta uno sha256 sbagliato («Il file scaricato da Microsoft non è
    quello atteso...»);
  - `/FINGI_FILE_CAMBIATO=1`: dopo aver bloccato l'installer scaricato prova a sovrascriverlo e a
    cancellarlo; deve essere rifiutato (nel log `scrittura riuscita: 0, cancellazione riuscita: 0`).
- **Architetture**: `ArchitecturesAllowed=x64compatible` ammette anche Windows 11 Arm64 (x64
  emulato), ma lì rilevamento e installer dei prerequisiti non sono mai stati provati.
- **Fonti**: Microsoft Learn, «Windows App SDK deployment guide for framework-dependent unpackaged
  apps» (pacchetti di un runtime completo, controllo per l'utente, codici dell'installer),
  «Windows App SDK deployment architecture and overview» (Framework, Main, Singleton, DDLM),
  «Initialize the Windows App SDK Framework package dynamically», «Latest Windows App SDK
  downloads», «Redistribute Visual C++ Files»; sorgenti del Windows App SDK su GitHub
  (`dev/WindowsAppRuntime_BootstrapDLL/MddBootstrap.cpp`, `dev/DynamicDependency/API/MddWin11.h`,
  `dev/Common/IsWindowsVersion.h`, `installer/dev/install.cpp`); documentazione di Inno Setup
  (CreateDownloadPage, PrepareToInstall).

### Versioni e build automatica

- Versione semantica, tag `vX.Y.Z` → GitHub Actions su `windows-latest`:
  1. build app + estensione + test Core e harness (i test del motore che richiedono
     modelli girano solo in locale; in CI `test_refine.py` e i test del catalogo);
  2. prepara `runtime\` (scarica Python embeddable e wheel con hash verificati,
     `pip install --target`);
  3. installa Inno Setup nella versione fissata (`build\inno-setup.json`, sha256),
     costruisce il Setup e lo allega alla Release in bozza con `SHA256SUMS.txt` e le note
     dal changelog.
- `requirements` divisi in `cpu-requirements.lock` e `gpu-requirements.lock`
  (pip-tools, con hash), aggiornati di proposito.
- Nell'app, sezione Impostazioni → "Informazioni": in cima l'interruttore "Cerca nuove versioni" con
  l'avviso "Versione X disponibile" (controllo su GitHub Releases al più una volta al giorno,
  disattivabile; nessun download automatico); poi due riquadri chiusi, "BackDropped" (versione,
  "Fatta da" con il logo di volo34 come tracciato nel colore del testo del tema, licenza GPL-3.0,
  codice sorgente) e "Progetti usati" (solo collegamenti, in fondo "Licenze di terze parti").
- File di contorno: `THIRD-PARTY-NOTICES.md` (licenze di ciò che distribuiamo: Python,
  torch, onnxruntime, OpenCV, SharpShell, CommunityToolkit, icone Fluent, Windows App
  SDK, …), `SECURITY.md`, `CHANGELOG.md`. Nel programma installato gli avvisi stanno in
  `app\THIRD-PARTY-NOTICES.txt` (come `app\LICENSE.txt`): un `.txt` si apre su ogni Windows, e
  «Licenze di terze parti» apre quello.

### Cose da verificare presto (rischi)

1. torch CPU e onnxruntime funzionano da Python **embeddable** con `._pth` (niente
   `site`, niente venv): da provare subito con un prototipo.
2. Dimensione reale dell'installer e tempo d'installazione (con l'MSI: ~380 MB e
   ~220 s; il Setup di Inno: vedi il rapporto T7 e la prova completa).
3. Il download GPU con `--require-hashes` da PyPI/indice PyTorch, ripreso dopo
   un'interruzione.
4. Export ONNX: sulle macchine senza GPU velocizzano ~2× ma oggi si generano solo con
   `export_onnx.py` (torch + molta RAM). Opzione per dopo: pubblicare gli export come
   file scaricabili dalla sezione Modelli (voci del catalogo), con revisione fissata.

## Cosa resta al costruttore

Dettagli del Setup (pagine, codice Pascal), struttura del workflow di Actions,
formato del changelog, testi (glossario della revisione dei testi).
