# Fase 2e — Gestione dei modelli e catalogo online

Data: 2026-12-01. Richiesta dell'utente: un posto nell'app per vedere, scaricare e
togliere i modelli, e poter aggiungere un modello nuovo senza ricompilare l'app. Il
catalogo si aggiorna da internet (dal repository GitHub pubblico del progetto) già in
questa fase. Oggi i modelli sono scritti nel codice in due posti (`removebg/registry.py`
e `app/RemoveBackground.Core/ModelCatalog.cs`) e si scaricano in silenzio al primo uso.

## 1. Il catalogo

Un file JSON, unica fonte per motore e app: `removebg/catalogo.json` (nel repo, incluso
nell'app e nel pacchetto). Schema (versione 1):

```json
{
  "versione_schema": 1,
  "aggiornato": "2026-12-01",
  "modelli": [
    {
      "chiave": "birefnet_hr_matting",
      "nome": "Preciso",
      "descrizione": "Il più preciso, anche su capelli e pelo.",
      "caricatore": "transformers_seg",
      "repo": "ZhengPeng7/BiRefNet_HR-matting",
      "revisione": "<hash del commit HuggingFace, 40 caratteri>",
      "risoluzione": 2048,
      "dimensione_mb": 420,
      "licenza": "MIT",
      "tempi": { "cpu_s": 70, "gpu_s": 2 },
      "nel_selettore": true
    }
  ]
}
```

- `caricatore` nomina un caricatore che esiste nel motore (`transformers_seg`, `ben2`,
  `inspyrenet`, …: quelli di `registry.py`). Un modello nuovo della stessa famiglia =
  una voce nuova, nessun codice. Un caricatore sconosciuto = voce ignorata dal motore e
  mostrata come "non supportata da questa versione" nell'app.
- `revisione` è **obbligatoria** e fissa: i BiRefNet si caricano con
  `trust_remote_code`, cioè eseguono codice Python dal repository HuggingFace. Con la
  revisione fissata si esegue solo il codice della versione approvata. I valori iniziali
  sono gli hash degli snapshot già nella cache di questo PC (quelli misurati).
- `nel_selettore: false` = nel catalogo ma non proposto (es. `ben2`, mai provato
  dall'app; `rmbg2`, licenza CC BY-NC).
- Voci iniziali: i 4 modelli di oggi (`birefnet_hr_matting` Preciso,
  `birefnet_matting` Equilibrato, `birefnet_lite` Rapido nel selettore; `ben2` fuori),
  con nomi e descrizioni dei testi approvati (vedi `ModelCatalog.cs` di oggi).
- I preset restano in `presets.py` (`veloce`/`normale`/`massima` → modello predefinito +
  raffinamento). Un test verifica che ogni modello predefinito sia nel catalogo e nel
  selettore.

## 2. Il motore

- `registry.py` costruisce le sue SPECS dal catalogo (file indicato con `--catalogo
  <percorso>`, altrimenti `removebg/catalogo.json`); il codice dei caricatori resta.
  Ogni caricamento HuggingFace passa `revision=<revisione>`.
- Comandi nuovi, per **aggiunta** (il contratto esistente non cambia: stessi eventi,
  stessi codici 0/1/2 per l'elaborazione delle foto):
  - `python -m removebg modelli [--catalogo P]` → un evento JSON per modello:
    `{"event":"model","key":…,"installed":true|false,"size_bytes":…,"revision":…}`, poi
    `{"event":"done"}`.
  - `python -m removebg scarica <chiave> [--catalogo P]` → `{"event":"download_start",
    "key","total_bytes"}`, `{"event":"download_progress","key","done_bytes","total_bytes"}`
    (al più ~4 al secondo), `{"event":"download_done","key","size_bytes","already_present"}` oppure
    `{"event":"fatal","message"}` (messaggi utente in italiano, come gli altri).
    Scarica **solo** la revisione del catalogo (`snapshot_download(repo,
    revision=…)`), annullabile con `cancel` su stdin come l'elaborazione.
  - `python -m removebg rimuovi <chiave>` → cancella quella revisione dalla cache
    HuggingFace (`scan_cache_dir` / `delete_revisions`), evento `{"event":"removed",…}`.
- Elaborare con un modello non scaricato: come oggi lo scarica al volo (compatibilità), ma
  l'app d'ora in poi offre solo modelli scaricati.
- Test in `bakeoff/test_engine.py`: lettura del catalogo (voci valide, caricatore
  sconosciuto, revisione mancante = voce scartata), `modelli` su una cache finta
  (`HF_HUB_CACHE` temporanea), `scarica` di un repository minuscolo pubblico o simulato,
  `rimuovi`, annullamento.

## 3. L'app

- **Core**: `ModelCatalog` legge il catalogo (non più valori nel codice); la scelta del
  modello per preset accetta solo chiavi del catalogo `nel_selettore`; le regole
  strict/lenient/save di `removebg.settings.json` restano.
- **Catalogo online**: all'avvio (al più una volta al giorno, in background, senza
  bloccare la UI) l'app scarica `catalogo.json` e `catalogo.json.sig` dall'indirizzo in
  `removebg.settings.json` → chiave `CatalogUrl` (vuota per ora: il repository pubblico
  non esiste ancora; vuota = niente rete). Verifica la **firma** (ECDSA P-256, SHA-256)
  con la chiave pubblica inclusa nell'app; accetta il catalogo solo se la firma è valida
  e `versione_schema` è supportata; lo salva in `%LOCALAPPDATA%\RemoveBackground\catalogo\`
  e da lì lo passa al motore con `--catalogo`. Firma non valida, rete assente, file
  rotto → resta il catalogo precedente (o quello incluso), riga nel log, nessun errore a
  schermo. Mai codice o URL presi da un catalogo non firmato.
- **Firma**: un piccolo strumento da riga di comando nel repo (es. `app/tools/FirmaCatalogo`,
  .NET 10) con `genera-chiavi` e `firma <catalogo.json>`. La chiave **privata** sta fuori
  dal repository (`%USERPROFILE%\.removebg\firma-catalogo-privata.pem`, mai committata:
  aggiungere la regola a `.gitignore` per sicurezza); la pubblica in
  `catalogo/chiave-pubblica.pem` e inclusa nell'app. Il `catalogo.json.sig` del repo si
  rigenera con lo strumento.
- **Impostazioni → nuova sezione "Modelli"** (tra "Qualità dello scontorno" e
  "Prestazioni", stile SettingsCard/SettingsExpander come il resto): una scheda per ogni
  modello del catalogo con nome, descrizione, dimensione, licenza e stato:
  `Scaricato · 420 MB` (pulsante **Rimuovi**) o `Non scaricato` (pulsante **Scarica**,
  poi barra di avanzamento con MB e **Annulla**). Un modello in uso da un preset non si
  può rimuovere (pulsante disattivato con spiegazione). In fondo: "Catalogo aggiornato il
  <data>" e **Controlla aggiornamenti**. I download usano il motore (`scarica`), uno alla
  volta, e **mai mentre il motore sta elaborando foto** (mai due motori vivi: si mettono
  in coda dopo il lotto, o il lotto aspetta il download — scegli il più semplice e
  sicuro e scrivilo).
- I menu dei preset (Bassa/Media/Alta) mostrano solo modelli **scaricati**; se il modello
  scelto per un preset non è scaricato, la scheda lo dice e offre di scaricarlo.
- Testi in italiano nel tono di `.superpowers`/proposta-testi (glossario: "modello",
  "scaricare", niente gergo tecnico superfluo).

## Fuori

Conversione ONNX dal pulsante Scarica (minuti e molta RAM: resta `export_onnx.py`);
installer (Fase 5); pubblicazione del repository e valore di `CatalogUrl` (quando
l'utente sceglie il nome).

## Verifica

Test motore e Core/harness verdi; dal vero su PC A: la sezione Modelli mostra i 3 modelli
scaricati e `ben2` non scaricato (non nel selettore: decidere se mostrarlo in un gruppo
"Altri modelli"); scaricare un modello piccolo (es. `ben2` se il download è ragionevole,
oppure un modello di prova), vedere la barra, annullare, riscaricare, rimuovere; un
catalogo con firma sbagliata servito da un file locale (`CatalogUrl` = `file:///…`) viene
rifiutato; uno firmato giusto viene adottato.
