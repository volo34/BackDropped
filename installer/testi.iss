; Testi del Setup scritti per BackDropped: tutti qui, in un posto solo (revisione dei testi, T6).
; Due lingue: en (inglese, Default.isl) e it (italiano, Languages\Italian.isl); la sceglie Inno
; dalla lingua dell'interfaccia di Windows ([Languages] e LanguageDetectionMethod in BackDropped.iss),
; inglese per tutte le altre. Le pagine standard (Benvenuto, Pronto, Avanzamento, Fine, Annulla, la
; conferma della disinstallazione) arrivano gia' tradotte dai file .isl di Inno Setup.
; Ogni testo qui sotto c'e' in tutte e due le lingue (en.Nome= e it.Nome=): ISCC avvisa se ne manca una.
; Glossario dell'app: "scheda video NVIDIA" / "NVIDIA graphics card" e "processore" / "processor",
; mai GPU/CPU/CUDA; l'impostazione e la pagina si chiamano "Accelerazione hardware" / "Hardware
; acceleration". Inglese in sentence case, asciutto come l'italiano.
; %1, %2 = valori inseriti dal codice (FmtMessage); %n = a capo.

[CustomMessages]
; Separatore dei decimali dei GB della scheda (RilevaNvidia: 5,9 / 5.9).
en.SeparatoreDecimale=.
it.SeparatoreDecimale=,

; Pagina «Accelerazione hardware» (senza sottotitolo: la casella dice gia' cosa fa).
; La dimensione del download del supporto NVIDIA: scritta qui e basta (l'app ha la sua, NvidiaTexts.DownloadSize).
en.TitoloAccelerazioneHardware=Hardware acceleration
it.TitoloAccelerazioneHardware=Accelerazione hardware
en.CasellaNvidia=NVIDIA graphics card support (about a 2.5 GB download)
it.CasellaNvidia=Supporto scheda video NVIDIA (scarica circa 2,5 GB)
; %1 = nome della scheda (DriverDesc), %2 = memoria in GB per difetto con una cifra (5,9 / 5.9).
en.SpiegazioneConsigliato=Found: %1, %2 GB. Much faster than the processor. The download starts the first time you open the app.
it.SpiegazioneConsigliato=Trovata: %1, %2 GB. Molto più veloce del processore. Il download parte al primo avvio dell'app.
en.SpiegazioneForzatura=Found: %1, %2 GB, less than the recommended 6 GB. Only used with “Use the card even with low memory” turned on.
it.SpiegazioneForzatura=Trovata: %1, %2 GB, meno dei 6 GB consigliati. Serve solo con «Usa la scheda anche se ha poca memoria» attivo.
en.SpiegazioneAssente=No NVIDIA graphics card found.
it.SpiegazioneAssente=Nessuna scheda video NVIDIA trovata.
en.NotaImpostazioni=You can add or remove it later in Settings > Performance.
it.NotaImpostazioni=Puoi aggiungerlo o toglierlo dopo, da Impostazioni > Prestazioni.

; Prerequisiti Microsoft (Fase 5b). Pagina «Pronto»: %1 = versione, %2 = dimensione in MB.
en.MemoComponenti=Microsoft components to download and install:
it.MemoComponenti=Componenti Microsoft da scaricare e installare:
en.MemoWar=Windows App Runtime %1 (about %2 MB)
it.MemoWar=Windows App Runtime %1 (circa %2 MB)
en.MemoVc=Visual C++ Redistributable (about %1 MB), with administrator permission
it.MemoVc=Visual C++ Redistributable (circa %1 MB), con il permesso di amministratore
; Pagine di download e installazione.
en.TitoloComponenti=Microsoft components
it.TitoloComponenti=Componenti Microsoft
en.DownloadComponenti=Downloading the Microsoft components {#NomeApp} needs.
it.DownloadComponenti=Download dei componenti Microsoft che servono a {#NomeApp}.
en.InstallazioneComponenti=Installing the Microsoft components {#NomeApp} needs.
it.InstallazioneComponenti=Installazione dei componenti Microsoft che servono a {#NomeApp}.
en.InstallazioneVc=Installing Visual C++ Redistributable...
it.InstallazioneVc=Installazione di Visual C++ Redistributable...
en.PermessoVc=Administrator permission is needed: choose Yes.
it.PermessoVc=Serve il permesso di amministratore: scegli Sì.
en.InstallazioneWar=Installing Windows App Runtime...
it.InstallazioneWar=Installazione di Windows App Runtime...
; Errori: il Setup si ferma prima di copiare i file. %1 = codice d'errore o nome del componente.
en.SenzaRete=An internet connection is needed to download the missing Microsoft components.
it.SenzaRete=Serve una connessione a Internet per scaricare i componenti Microsoft mancanti.
en.FileNonAtteso=The file downloaded from Microsoft isn't the expected one. Try again later.
it.FileNonAtteso=Il file scaricato da Microsoft non è quello atteso. Riprova più tardi.
en.DownloadNonRiuscito=Couldn't download the Microsoft components. See the log for details.
it.DownloadNonRiuscito=Download dei componenti Microsoft non riuscito. Dettagli nel log.
en.DownloadAnnullato=Download canceled. {#NomeApp} needs the Microsoft components.
it.DownloadAnnullato=Download annullato. {#NomeApp} richiede i componenti Microsoft.
en.VcRifiutato=Installing Visual C++ Redistributable needs administrator permission. Try again and choose Yes.
it.VcRifiutato=Per installare il Visual C++ Redistributable serve il permesso di amministratore. Riprova e scegli Sì.
en.VcNonRiuscito=Couldn't install Visual C++ Redistributable (code %1). See the log for details.
it.VcNonRiuscito=Installazione di Visual C++ Redistributable non riuscita (codice %1). Dettagli nel log.
en.WarNonRiuscito=Couldn't install Windows App Runtime (code %1). See the log for details.
it.WarNonRiuscito=Installazione di Windows App Runtime non riuscita (codice %1). Dettagli nel log.
en.AncoraMancante=%1 is still missing after the installation. See the log for details.
it.AncoraMancante=%1 risulta ancora mancante dopo l'installazione. Dettagli nel log.
en.WarIncompleto=Part of Windows App Runtime is still missing after the installation. See the log for details.
it.WarIncompleto=Dopo l'installazione manca ancora una parte di Windows App Runtime. Dettagli nel log.
en.ProvaFerma=Test setup: components downloaded and verified, not installed.
it.ProvaFerma=Setup di prova: componenti scaricati e verificati, non installati.

; %1 = nome dell'app.
en.VersionePiuNuova=A newer version of %1 is already installed. Uninstall it to install this one.
it.VersionePiuNuova=È già installata una versione più recente di %1. Disinstallala per installare questa.

; Descrizione del collegamento nel menu Start.
en.DescrizioneCollegamento=Remove the background from photos
it.DescrizioneCollegamento=Rimuovi lo sfondo dalle foto

; Disinstallazione: una sola domanda, Sì/No, predefinito No.
en.DomandaDisinstallaDati=Also delete settings and downloaded models? If you choose No, they stay on this PC.
it.DomandaDisinstallaDati=Eliminare anche impostazioni e modelli scaricati? Cliccando No restano sul PC.

; Italian.isl scrive "Si" senza accento nei pulsanti (ButtonYes, YesRadio): qui «Sì», come «Sì a tutto» che ce l'ha gia'.
[Messages]
it.ButtonYes=&Sì
it.YesRadio=&Sì, riavvia il sistema adesso
; Pagina di download dei componenti Microsoft: Italian.isl lascia il pulsante in inglese.
it.ButtonStopDownload=&Interrompi download
it.DownloadingLabel2=Download in corso...
