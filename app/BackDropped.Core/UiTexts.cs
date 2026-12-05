using static BackDropped.Core.Lang;

namespace BackDropped.Core;

/// <summary>
/// I testi fissi dello XAML dell'app (finestra della coda e pagina Impostazioni), letti con
/// <c>{x:Bind core:UiTexts.Nome}</c>: niente .resw ne' x:Uid, la stessa scelta della lingua di tutto il resto
/// (<see cref="Lang"/>), controllata dal compilatore XAML. Una proprieta' per testo; i testi costruiti
/// con dei dati stanno accanto al codice che li usa.
/// </summary>
public static class UiTexts
{
    // ---- comuni ----
    public static string Settings => T("Impostazioni", "Settings");
    public static string RestoreSettings => T("Ripristina impostazioni", "Restore settings");
    public static string SettingsFileError => T("Errore nel file di configurazione", "Error in the configuration file");
    public static string Recommended => T("Consigliato", "Recommended");
    public static string Download => T("Scarica", "Download");
    public static string Remove => T("Rimuovi", "Remove");
    public static string Cancel => T("Annulla", "Cancel");
    public static string Restore => T("Ripristina", "Restore");
    public static string DetailsInLog => T("Dettagli nel log.", "See the log for details.");

    // ---- finestra della coda ----
    public static string CancelAll => T("Annulla tutto", "Cancel all");
    public static string BatchFailed => T("Elaborazione non riuscita", "Processing failed");
    public static string OpenLog => T("Apri log", "Open log");
    public static string ModelRetired => T("Modello non più disponibile", "Model no longer available");
    public static string OpenSettings => T("Apri Impostazioni", "Open Settings");
    public static string StayOpen => T("Mantieni aperta", "Keep open");
    public static string QueueList => T("Foto in coda", "Queued photos");
    public static string CancelThisPhoto => T("Annulla questa foto", "Cancel this photo");
    public static string Ready => T("Pronta", "Ready");
    public static string ShowInExplorer => T("Mostra in Esplora file (doppio clic)", "Show in File Explorer (double-click)");
    public static string Failed => T("Non riuscita", "Failed");
    public static string EmptyQueue => T("Nessuna foto in coda", "No photos in the queue");
    public static string EmptyQueueHint => T(
        "Fai clic con il pulsante destro su una foto in Esplora file e scegli «Rimuovi sfondo».",
        "Right-click a photo in File Explorer and choose “Remove background”.");

    // ---- Impostazioni: qualita' ----
    public static string Quality => T("Qualità", "Quality");
    public static string QualityHint => T("Modello usato da ogni qualità.", "Model used by each quality.");
    public static string Low => ModelCatalog.QualityName("veloce");
    public static string Medium => ModelCatalog.QualityName("normale");
    public static string High => ModelCatalog.QualityName("massima");
    public static string DownloadLowModel => T("Scarica il modello per la qualità bassa", "Download the model for Low quality");
    public static string DownloadMediumModel => T("Scarica il modello per la qualità media", "Download the model for Medium quality");
    public static string DownloadHighModel => T("Scarica il modello per la qualità alta", "Download the model for High quality");
    public static string LowModel => T("Modello per la qualità bassa", "Model for Low quality");
    public static string MediumModel => T("Modello per la qualità media", "Model for Medium quality");
    public static string HighModel => T("Modello per la qualità alta", "Model for High quality");

    // ---- Impostazioni: modelli ----
    public static string Models => T("Modelli", "Models");
    public static string ModelsUnavailable => T("Stato dei modelli non disponibile", "Model status unavailable");
    public static string ModelsUnavailableMessage => T("Le foto vengono elaborate lo stesso. Dettagli nel log.", "Photos are still processed. See the log for details.");
    public static string CatalogHeader => T("Catalogo", "Catalog");
    public static string CheckCatalog => T("Controlla aggiornamenti", "Check for updates");
    public static string CheckCatalogName => T("Controlla aggiornamenti del catalogo dei modelli", "Check for model catalog updates");
    public static string AvailableModels => T("Modelli disponibili", "Available models");
    public static string OtherModels => T("Altri modelli", "Other models");

    // ---- Impostazioni: prestazioni ----
    public static string Performance => T("Prestazioni", "Performance");
    public static string HardwareAcceleration => T("Accelerazione hardware", "Hardware acceleration");
    public static string HardwareAccelerationHint => T("Usa la scheda video NVIDIA, se presente.", "Uses the NVIDIA graphics card, if present.");
    public static string DeviceAuto => T("Automatica (consigliato)", "Automatic (recommended)");
    public static string DeviceCpu => T("Solo processore", "Processor only");
    public static string NvidiaSupport => NvidiaTexts.Header;
    public static string RemoveNvidia => T("Rimuovi il supporto per la scheda video NVIDIA", "Remove NVIDIA graphics card support");
    public static string ForceGpu => T("Usa la scheda anche se ha poca memoria", "Use the card even with low memory");
    public static string ForceGpuHint => T(
        "Per schede con meno di 6 GB. Rischio di surriscaldamento; può essere più lenta del processore.",
        "For cards with less than 6 GB. Risk of overheating; may be slower than the processor.");

    // ---- Impostazioni: avanzate ----
    public static string Advanced => T("Avanzate", "Advanced");
    public static string ShellMenuToggle => T("Mostra «Rimuovi sfondo» in Esplora file", "Show “Remove background” in File Explorer");
    public static string ShellMenuHint => T("In Windows 11 la voce è in «Mostra altre opzioni».", "In Windows 11, it's under “Show more options”.");
    public static string MenuIcons => T("Colore delle icone del menu", "Menu icon color");
    public static string MenuIconsHint => T("Vale dal prossimo menu aperto.", "Applies the next time the menu opens.");
    public static string MenuIconsAuto => T("Automatico (segue il tema)", "Automatic (follows the theme)");
    public static string MenuIconsLight => T("Chiare (per menu scuri)", "Light (for dark menus)");
    public static string MenuIconsDark => T("Scure (per menu chiari)", "Dark (for light menus)");
    public static string PythonHint => T("Modificalo solo se hai spostato o reinstallato Python.", "Change it only if you moved or reinstalled Python.");
    public static string PythonPath => T("Percorso di python.exe", "Path to python.exe");
    public static string Browse => T("Sfoglia…", "Browse…");
    public static string BrowsePython => T("Sfoglia per scegliere python.exe", "Browse for python.exe");
    public static string OpenFolder => T("Apri cartella", "Open folder");
    public static string OpenLogsFolder => T("Apri cartella dei log", "Open the logs folder");
    public static string ResetDefaults => T("Ripristina le impostazioni predefinite", "Restore default settings");
    public static string ResetDefaultsHint => T("Reimposta qualità e accelerazione hardware.", "Resets quality and hardware acceleration.");

    // ---- Impostazioni: informazioni ----
    public static string About => T("Informazioni", "About");
    public static string UpdateHint => T("Installala sopra a questa: impostazioni e modelli restano.", "Install it over this one: settings and models are kept.");
    public static string OpenPage => T("Apri la pagina", "Open the page");
    public static string CheckUpdates => T("Cerca nuove versioni", "Check for new versions");
    public static string Author => T("Autore", "Author");
    public static string AuthorLink => T($"Apri il profilo GitHub di {AppIdentity.AuthorName}", $"Open {AppIdentity.AuthorName}'s GitHub profile");
    public static string License => T("Licenza", "License");
    public static string ReadLicense => T("Leggi la licenza GPL-3.0", "Read the GPL-3.0 license");
    public static string SourceCode => T("Codice sorgente", "Source code");
    public static string OpenSourceCode => T("Apri il codice sorgente su GitHub", "Open the source code on GitHub");
    public static string ProjectsUsed => T("Progetti usati", "Projects used");
    public static string BuiltWithDinov3 => T("BEN3 e withoutBG: Built with DINOv3", "BEN3 and withoutBG: Built with DINOv3");
    public static string WindowsAppSdk => T("Windows App SDK e WinUI 3", "Windows App SDK and WinUI 3");
    public static string ThirdPartyLicenses => T("Licenze di terze parti", "Third-party licenses");
    public static string OpenThirdPartyLicenses => T("Apri le licenze di terze parti", "Open the third-party licenses");
}
