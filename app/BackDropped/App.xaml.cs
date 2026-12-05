using System.Collections.Concurrent;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using BackDropped.Core;

namespace BackDropped;

/// <summary>Una richiesta arrivata da un lancio: o un lotto valido, o il messaggio per l'utente.</summary>
public sealed record PendingActivation(LaunchRequest? Request, string? Error)
{
    // Si analizza subito, sul thread che riceve l'attivazione: l'elenco di --input-files va
    // letto finche' esiste, chi lo ha creato puo' cancellarlo appena il lancio e' partito.
    public static PendingActivation FromArgs(IReadOnlyList<string> args)
    {
        // Lancio senza argomenti: solo la finestra, nessun errore (la pagina Impostazioni lo rende sensato).
        if (CommandLine.IsBareLaunch(args)) return new PendingActivation(null, null);
        try { return new PendingActivation(CommandLine.Parse(args), null); }
        catch (CommandLineException ex)
        {
            if (ex.InnerException is not null) Program.Log($"Richiesta non letta: {ex.InnerException}");
            return new PendingActivation(null, ex.Message);
        }
    }
}

public partial class App : Application
{
    // Le attivazioni arrivano da Main (la prima) e dal pool (le reindirizzate), anche prima che
    // finestra e controller esistano: restano qui finche' il thread della UI non le consuma.
    // Gate rende atomici "metto in coda" e "c'e' gia' qualcuno che consuma?", cosi' una richiesta
    // arrivata a cavallo dell'avvio non resta nel buffer senza che nessuno la prenda.
    private static readonly object Gate = new();
    private static App? _ready;

    private MainWindow? _window;
    private DispatcherQueue? _dispatcher;

    public static ConcurrentQueue<PendingActivation> PendingRequests { get; } = new();

    public BatchQueue Queue { get; } = new();

    /// <summary>
    /// I cataloghi dei modelli (Fase 2e): quello incluso in removebg\catalogo.json accanto all'exe e
    /// quello scaricato e firmato in %LOCALAPPDATA%\BackDropped\catalogo\.
    /// </summary>
    public static CatalogStore Catalogs { get; } = new(
        CatalogStore.IncludedPathIn(AppContext.BaseDirectory), CatalogStore.DefaultDownloadedDirectory, CatalogSignature.EmbeddedPublicKey);

    /// <summary>Il catalogo che vale adesso: si rilegge a ogni lotto e a ogni apertura delle Impostazioni (pochi KB).</summary>
    public static CatalogSelection CurrentCatalog() => Catalogs.Load(Program.Log);

    /// <summary>Il controller unico della coda; esiste da <see cref="OnLaunched"/> in poi.</summary>
    public QueueController? Controller { get; private set; }

    /// <summary>Il supporto NVIDIA (Fase 5); senza runtime\ accanto all'app e' «non disponibile».</summary>
    public NvidiaManager? Nvidia { get; private set; }

    /// <summary>L'ultimo controllo delle versioni (null finche' non e' finito).</summary>
    public static UpdateCheckResult? LatestUpdate { get; private set; }

    public App()
    {
        InitializeComponent();
        // Un'eccezione non gestita (per esempio in un async void della UI) chiude l'app: prima resta
        // almeno una riga nel log, altrimenti la finestra sparisce senza traccia.
        UnhandledException += (_, e) => Program.Log($"Errore non gestito, l'app si chiude: {e.Exception}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Program.Log($"Errore non osservato in un'attività: {e.Exception}");
            e.SetObserved();
        };
    }

    /// <summary>Da qualunque thread: accoda la richiesta e, se la UI c'e', la fa consumare.</summary>
    public static void Post(PendingActivation activation)
    {
        App? ready;
        lock (Gate)
        {
            PendingRequests.Enqueue(activation);
            ready = _ready;
        }
        // TryEnqueue fallisce solo se il dispatcher si sta spegnendo, cioe' la finestra e' gia'
        // chiusa e il processo sta uscendo: la richiesta resta nel buffer e muore con lui. Resta
        // almeno traccia nel log; il caso e' una finestra di millisecondi dopo una chiusura.
        if (ready is not null && !ready._dispatcher!.TryEnqueue(ready.DrainPending))
            Program.Log("Richiesta persa: l'app si sta chiudendo.");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Pulizia dei cataloghi scaricati vecchi: solo qui, prima che parta qualunque motore o comando.
        Catalogs.PruneOldVersions();

        _window = new MainWindow(Queue);
        _dispatcher = _window.DispatcherQueue;

        // Le impostazioni si rileggono all'avvio di ogni lotto (la pagina le salva subito e
        // valgono dal prossimo lotto); all'avvio dell'app si leggono per mostrare subito un
        // file rotto. Un file rotto non si ignora (vedi EngineSettings.Load): la finestra si
        // apre lo stesso e ogni lotto fallisce con questo messaggio sulle sue righe.
        // Installata: impostazioni e log in %LOCALAPPDATA%\BackDropped, Python e motore accanto
        // all'app; in sviluppo tutto accanto all'exe (Program.Layout, Fase 5).
        var layout = Program.Layout;
        var settingsPath = layout.SettingsPath;
        var defaults = EngineSettings.DefaultsFor(layout);
        _window.InitializeSettings(settingsPath, defaults);
        // L'errore e' gia' nell'InfoBar (ShowSettingsError): la finestra si apre lo stesso.
        try { LoadSettings(); }
        catch (InvalidOperationException) { }

        EngineSettings LoadSettings()
        {
            try
            {
                var catalog = CurrentCatalog();
                var s = EngineSettings.Load(settingsPath, defaults, catalog.Catalog);
                // «Usa la scheda anche se ha poca memoria» vale solo con il supporto NVIDIA su disco:
                // senza, --device cuda fermerebbe le foto.
                s = s with { CatalogPath = catalog.PathForBatches, ForceGpu = s.ForceGpu && Nvidia?.IsInstalled == true };
                _window.ClearSettingsError();
                // Modelli scelti che il catalogo non propone piu': si usa il predefinito, con un avviso.
                foreach (var (preset, model) in s.RetiredModels)
                    Program.Log($"Modello «{model}» per {preset} non nel catalogo in uso: si usa il predefinito {ModelCatalog.DefaultModels[preset]}.");
                _window.ShowRetiredModels(ModelTexts.Retired(s.RetiredModels, catalog.Catalog));
                return s;
            }
            catch (InvalidOperationException ex)
            {
                // All'utente la frase breve, al log il motivo tecnico e il percorso.
                // Solo il file rotto ha la sua barra; ogni altro errore lo mappa il controller (messaggio breve, testo nel log).
                if (ex is SettingsFileException file)
                {
                    Program.Log(file.LogText);
                    _window.ShowSettingsError(file.Message);
                }
                else Program.Log($"Impostazioni non leggibili: {ex}");
                throw;
            }
        }

        // Il controller va chiamato solo dal thread della UI: gli eventi del motore ci arrivano
        // dal contesto del dispatcher della finestra, e anche l'avvio del lotto parte da li'.
        Controller = new QueueController(Queue,
            (batch, files, onEvent) => EngineRunner.Start(LoadSettings(), batch.Preset, files, onEvent),
            new DispatcherQueueSynchronizationContext(_dispatcher))
        {
            // Il testo tecnico degli errori va nel log dell'app; all'utente «Dettagli nel log.».
            Log = Program.Log,
        };
        _window.Attach(Controller);

        // Gestione dei modelli (Fase 2e): i comandi del motore passano dalla stessa coda delle foto.
        // Impostazioni indulgenti: con un file rotto si vede e si scarica lo stesso (servono solo
        // Python, argomenti e cartelle).
        var models = new ModelManager(Controller, () =>
        {
            var catalog = CurrentCatalog();
            return (EngineSettings.LoadLenient(settingsPath, defaults, catalog.Catalog), catalog);
        }, EngineRunner.StartCommand, DownloadedModels.PathIn(layout.DataDirectory));
        _window.AttachModels(models, force => CheckCatalogAsync(settingsPath, defaults, force));

        // Supporto NVIDIA (Fase 5): installazione e rimozione passano dalla stessa coda.
        Nvidia = new NvidiaManager(Controller, layout.RuntimeDirectory is { } runtime ? new NvidiaRuntime(runtime, Path.Combine(layout.DataDirectory, "cache", "pip-tmp")) : null,
            () => layout.LogDirectory);
        // Nel log solo i cambi di stato (l'avanzamento del download e' nel log nvidia-*.log).
        var lastStatus = Nvidia.State.Status;
        Nvidia.Changed += (_, _) =>
        {
            var status = Nvidia.State.Status;
            if (Interlocked.Exchange(ref lastStatus, status) != status)
                Program.Log($"Supporto NVIDIA: {status}{(Nvidia.Error is { } error ? $" ({error})" : "")}.");
        };
        _window.AttachNvidia(Nvidia, () => CheckUpdatesAsync(settingsPath, defaults));

        // Catalogo online: in background, al piu' una volta al giorno, mai un errore a schermo.
        _ = CheckCatalogAsync(settingsPath, defaults, force: false);
        // Versioni nuove: stesso ritmo, solo un avviso in Impostazioni > Informazioni.
        _ = CheckUpdatesAsync(settingsPath, defaults);

        _window.Activate();

        lock (Gate) _ready = this;
        DrainPending();
        // Dopo le richieste arrivate col lancio: le foto del menu partono subito (col processore) e il
        // download del supporto chiesto dall'installer gira accanto a loro, senza fermare la coda.
        StartRequestedNvidiaInstall(layout);
    }

    /// <summary>
    /// Controlla il catalogo online (CatalogUrl) fuori dal thread della finestra. Il risultato va nel
    /// log; un catalogo adottato aggiorna la pagina Impostazioni se e' aperta. Non lancia mai.
    /// </summary>
    private async Task<CatalogUpdateResult> CheckCatalogAsync(string settingsPath, EngineSettings defaults, bool force)
    {
        CatalogUpdateResult result;
        try
        {
            result = await Task.Run(() =>
            {
                var url = EngineSettings.LoadLenient(settingsPath, defaults, Catalog.Empty).CatalogUrl;
                return new CatalogUpdater(Catalogs).CheckAsync(url, force);
            });
        }
        catch (Exception ex)
        {
            result = new CatalogUpdateResult(CatalogUpdateOutcome.Failed, $"Controllo del catalogo non riuscito: {ex.Message}");
        }
        if (result.Outcome != CatalogUpdateOutcome.Disabled) Program.Log(result.Message);
        if (result.Outcome == CatalogUpdateOutcome.Adopted) _window?.OnCatalogChanged();
        return result;
    }

    /// <summary>
    /// Fuori dal thread della finestra: chiede a GitHub Releases se c'e' una versione nuova (al piu'
    /// una volta al giorno, mai con il controllo spento o senza indirizzo). L'esito va nel log e in
    /// <see cref="LatestUpdate"/>; la pagina Impostazioni lo mostra. Non lancia mai.
    /// </summary>
    private async Task CheckUpdatesAsync(string settingsPath, EngineSettings defaults)
    {
        UpdateCheckResult result;
        try
        {
            result = await Task.Run(() =>
            {
                var enabled = EngineSettings.LoadLenient(settingsPath, defaults, Catalog.Empty).CheckUpdates;
                return new UpdateChecker(Program.Layout.DataDirectory).CheckAsync(AppVersion.Current, enabled);
            });
        }
        catch (Exception ex)
        {
            result = new UpdateCheckResult(UpdateOutcome.Failed, null, $"Controllo delle versioni non riuscito: {ex.Message}");
        }
        if (result.Outcome != UpdateOutcome.Disabled) Program.Log(result.Message);
        LatestUpdate = result;
        _window?.OnUpdateChecked();
    }

    /// <summary>
    /// L'installer ha segnato «Supporto scheda video NVIDIA» (HKCU\Software\BackDropped,
    /// SupportoNvidiaRichiesto = 1): al primo avvio parte l'installazione e il valore torna a 0, cosi'
    /// un download non riuscito non riparte a ogni avvio (si riprova da Impostazioni > Prestazioni).
    /// </summary>
    private void StartRequestedNvidiaInstall(AppLayout layout)
    {
        if (!layout.Installed || Nvidia is null) return;
        try
        {
            if (!NvidiaRequest.Take(Microsoft.Win32.Registry.CurrentUser)) return;
            if (Nvidia.IsInstalled)
            {
                // «Da aggiornare»: il vecchio supporto resta in uso, ma non si scarica da soli 2,5 GB
                // all'insaputa dell'utente; Impostazioni > Prestazioni propone «Aggiorna».
                Program.Log(Nvidia.State.Status == NvidiaStatus.UpdateNeeded
                    ? "Supporto NVIDIA richiesto dall'installer: già installato ma da aggiornare per questa versione (non scaricato da solo, Impostazioni > Prestazioni > Aggiorna)."
                    : "Supporto NVIDIA richiesto dall'installer: già installato.");
                return;
            }
            if (NvidiaDetection.Detect() is not { } card)
            {
                Program.Log("Supporto NVIDIA richiesto dall'installer, ma nessuna scheda NVIDIA trovata: non installato.");
                return;
            }
            Program.Log($"Supporto NVIDIA richiesto dall'installer ({card.Name}, {NvidiaTexts.Gigabytes(card.MemoryBytes)}): download avviato.");
            _ = Nvidia.Install();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Program.Log($"Richiesta del supporto NVIDIA non leggibile: {ex.Message}");
        }
    }

    // Solo sul thread della UI. Che cosa fare di ogni richiesta (accodarla, tenerla da parte
    // durante una chiusura confermata, mostrarne l'errore) lo decide la finestra.
    private void DrainPending()
    {
        while (PendingRequests.TryDequeue(out var activation))
            _window!.Accept(activation);
    }
}
