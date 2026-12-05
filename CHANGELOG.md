# Registro delle modifiche

Tutte le modifiche rilevanti, una sezione per versione (formato ispirato a
[Keep a Changelog](https://keepachangelog.com/it-IT/1.1.0/), versioni
[semantiche](https://semver.org/lang/it/)). La build delle versioni pubblicate
(`.github/workflows/release.yml`) prende le note della Release dalla sezione
`## [X.Y.Z]` di questo file: una versione senza sezione non si pubblica.

## [0.1.0] - 2026-12-05

Prima versione pubblica.

### Aggiunto
- Catalogo con 10 modelli, ognuno col suo nome vero, e il badge «Consigliato»
  («Recommended») sui tre predefiniti.
- App, messaggi del motore, descrizioni dei modelli (catalogo numero 8) e installer in
  inglese e italiano: italiano se Windows è in italiano, altrimenti inglese. Per provare
  l'altra lingua: variabile d'ambiente `BACKDROPPED_LANG` (`it` o `en`), che l'app passa
  sempre al motore.
- Correzioni dalle revisioni del codice (code-review, sicurezza, prestazioni).
- App per Windows 10 e 11 che rimuove lo sfondo dalle foto senza connessione
  (dopo l'installazione e il download dei modelli): PNG con trasparenza a 16 bit,
  EXIF e profilo colore conservati, file accanto all'originale con il suffisso `_cutout`.
- Voce «Rimuovi sfondo» («Remove background» in inglese) nel menu del tasto destro di
  Esplora file, con Qualità bassa, media e alta.
- Finestra di elaborazione con la coda delle foto, Annulla per foto e Interrompi.
- Impostazioni: il modello di ogni qualità (predefiniti BiRefNet Lite per la bassa,
  BiRefNet Matting per la media, BiRefNet HR Matting per l'alta), rifinitura dei bordi,
  scheda video o processore.
- Sezione Modelli: download, controllo e rimozione dei modelli da un catalogo firmato,
  con revisioni fissate.
- Installer per utente (`BackDropped-Setup-X.Y.Z.exe`, senza amministratore salvo per i
  componenti Microsoft, vedi sotto) che segue il tema chiaro o scuro di Windows, con Python e le librerie per il processore
  già inclusi, e supporto scheda video NVIDIA facoltativo (circa 2,5 GB), scaricato
  dall'app al primo avvio o in seguito dalle Impostazioni. Una versione nuova si installa
  sopra quella vecchia, senza perdere impostazioni, modelli e supporto NVIDIA.
- Componenti Microsoft come prerequisiti, non inclusi nell'installer: se mancano, il Setup
  li scarica da Microsoft e li installa, Windows App Runtime 2.7 per l'utente e Visual C++
  Redistributable per tutto il PC (Windows chiede il permesso di amministratore). La
  connessione a Internet serve solo in quel caso. Su Windows 10 (e Windows 11 prima della
  24H2) il Setup controlla anche il pacchetto del runtime che serve solo lì (DDLM) e dopo
  l'installazione ricontrolla tutto. Se all'avvio il runtime manca (per esempio tolto dopo
  l'installazione), l'app chiede se installarlo e lo ripara da sola: scarica l'installer di
  Microsoft con lo stesso controllo dello sha256 del Setup, lo installa per l'utente senza
  amministratore e prosegue; mai il sito di Microsoft.
- Licenza GPL-3.0 con un permesso aggiuntivo (sezione 7) per collegare BackDropped ai
  componenti Microsoft (Windows App SDK e Runtime, Visual C++ Runtime, librerie di sistema):
  `LICENSE-EXCEPTION.md`, installato accanto a `LICENSE.txt`.
