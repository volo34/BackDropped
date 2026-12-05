using static BackDropped.Core.Lang;

namespace BackDropped.Core;

public enum ModelStatus
{
    /// <summary>Non ancora chiesto al motore, o il motore non sa rispondere (precedente alla Fase 2e).</summary>
    Unknown,
    Installed,
    NotInstalled,
    /// <summary>Nel catalogo ma il motore non lo riporta: caricatore sconosciuto a questa versione.</summary>
    Unsupported,
    /// <summary>Download chiesto, in attesa che il motore sia libero.</summary>
    Queued,
    Downloading,
    Cancelling,
    Removing,
}

/// <summary>Lo stato di un modello. DoneBytes/TotalBytes solo durante il download (TotalBytes null = non ancora noto).</summary>
public sealed record ModelState(ModelStatus Status, long SizeBytes = 0, long DoneBytes = 0, long? TotalBytes = null)
{
    public static readonly ModelState Unknown = new(ModelStatus.Unknown);
}

/// <summary>
/// Stato, download e rimozione dei modelli (spec Fase 2e §3) tramite i comandi del motore
/// «modelli», «scarica», «rimuovi», sempre dalla coda del <see cref="QueueController"/>: un comando
/// alla volta e mai insieme a un lotto di foto. Non conosce la UI: <see cref="Changed"/> arriva sul
/// contesto del controller (il thread della finestra nell'app).
/// </summary>
public sealed class ModelManager
{
    public static string UnexpectedStop => T("Il download si è interrotto in modo imprevisto. Dettagli nel log.", "The download stopped unexpectedly. See the log for details.");

    private readonly QueueController _controller;
    private readonly Func<(EngineSettings Settings, CatalogSelection Catalog)> _context;
    private readonly Func<EngineSettings, IReadOnlyList<string>, Action<EngineEvent>, IEngineRunner> _startCommand;
    private readonly object _gate = new();
    private readonly Dictionary<string, ModelState> _states = [];
    private readonly Dictionary<string, string> _errors = [];
    private readonly Dictionary<string, (EngineTask Task, Task Done)> _downloads = [];
    private Task? _refresh;
    private readonly Dictionary<string, Task<string?>> _removals = [];
    private readonly string? _registryPath;

    /// <summary>Il modello e' stato scelto per una qualita' mentre la rimozione aspettava il suo turno.</summary>
    public static string InUseAtStart => T("Modello in uso: non rimosso.", "Model in use: not removed.");

    public ModelManager(QueueController controller,
        Func<(EngineSettings Settings, CatalogSelection Catalog)> context,
        Func<EngineSettings, IReadOnlyList<string>, Action<EngineEvent>, IEngineRunner> startCommand,
        string? registryPath = null)
    {
        _controller = controller;
        _context = context;
        _startCommand = startCommand;
        _registryPath = registryPath;
    }

    public event EventHandler? Changed;

    /// <summary>Vero dopo una risposta completa del motore a «modelli».</summary>
    public bool StatusKnown { get; private set; }

    /// <summary>Vero mentre «modelli» e' in coda o in corso.</summary>
    public bool IsChecking { get { lock (_gate) return _refresh is { IsCompleted: false }; } }

    /// <summary>Perche' l'ultimo «modelli» non ha risposto (per il log e per una riga nella pagina); null se ha risposto.</summary>
    public string? ListError { get; private set; }

    public ModelState StateOf(string key)
    {
        lock (_gate) return _states.GetValueOrDefault(key, ModelState.Unknown);
    }

    /// <summary>L'ultimo errore di download o rimozione di quel modello, gia' per l'utente.</summary>
    public string? ErrorOf(string key)
    {
        lock (_gate) return _errors.GetValueOrDefault(key);
    }

    public bool IsInstalled(string key) => StateOf(key).Status == ModelStatus.Installed;

    /// <summary>Chiede lo stato al motore. Una richiesta gia' in corso non si ripete.</summary>
    public Task RefreshAsync()
    {
        Task refresh;
        lock (_gate)
        {
            if (_refresh is { IsCompleted: false }) return _refresh;
            _refresh = refresh = RefreshCore();
        }
        // Dopo l'assegnazione: chi riceve il primo Changed vede gia' IsChecking.
        Raise();
        return refresh;
    }

    private async Task RefreshCore()
    {
        var (settings, selection) = _context();
        var reported = new Dictionary<string, ModelStatusEvent>();
        var sawDone = false;
        string? fatal = null;
        var task = _controller.RunEngineTask("modelli", Start(settings, ["modelli"], selection), ev =>
        {
            switch (ev)
            {
                case ModelStatusEvent m: lock (_gate) reported[m.Key] = m; break;
                case CommandDoneEvent: sawDone = true; break;
                case FatalEvent f: fatal = f.Message; break;
            }
        });
        var result = await task.Completion.ConfigureAwait(false);
        lock (_gate)
        {
            if (sawDone)
            {
                StatusKnown = true;
                ListError = null;
                foreach (var model in selection.Catalog.Models)
                {
                    // Un download o una rimozione in corso hanno la precedenza sulla fotografia di prima.
                    if (_states.GetValueOrDefault(model.Key)?.Status is ModelStatus.Queued or ModelStatus.Downloading
                        or ModelStatus.Cancelling or ModelStatus.Removing)
                        continue;
                    _states[model.Key] = reported.TryGetValue(model.Key, out var m)
                        ? new ModelState(m.Installed ? ModelStatus.Installed : ModelStatus.NotInstalled, m.SizeBytes)
                        : new ModelState(ModelStatus.Unsupported);
                }
            }
            else
            {
                ListError = fatal ?? result.Error
                    ?? (result.Cancelled ? "controllo annullato" : $"il motore non ha risposto (uscita {result.Exit?.ExitCode}): forse è precedente alla gestione dei modelli");
            }
        }
        Raise();
    }

    /// <summary>
    /// Scarica un modello (in coda se il motore e' occupato). Il Task termina a download finito,
    /// riuscito o no; un secondo clic sullo stesso modello restituisce lo stesso download.
    /// </summary>
    public Task Download(string key)
    {
        lock (_gate)
        {
            if (_downloads.TryGetValue(key, out var running)) return running.Done;
        }
        var (settings, selection) = _context();
        var before = StateOf(key);
        lock (_gate)
        {
            // In attesa prima di accodare: gli eventi del motore possono arrivare subito, da un altro thread.
            _errors.Remove(key);
            _states[key] = new ModelState(ModelStatus.Queued);
        }
        Raise();
        var sawDone = false;
        var downloadedByUs = false;
        var sawCancelled = false;
        var sawStarted = false;
        string? fatal = null;
        var task = _controller.RunEngineTask($"scarica {key}", Start(settings, ["scarica", key], selection), isDownload: true, onEvent: ev =>
        {
            lock (_gate)
            {
                switch (ev)
                {
                    case DownloadStartEvent s when s.Key == key:
                        sawStarted = true;
                        if (_states.GetValueOrDefault(key)?.Status != ModelStatus.Cancelling)
                            _states[key] = new ModelState(ModelStatus.Downloading, 0, 0, s.TotalBytes);
                        break;
                    case DownloadProgressEvent p when p.Key == key:
                        if (_states.GetValueOrDefault(key)?.Status != ModelStatus.Cancelling)
                            _states[key] = new ModelState(ModelStatus.Downloading, 0, p.DoneBytes, p.TotalBytes);
                        break;
                    case DownloadDoneEvent d when d.Key == key:
                        sawDone = true;
                        // Solo se il motore dice con certezza di aver scaricato: una revisione gia' nella
                        // cache (HF_HOME condivisa) e' di un altro programma e la disinstallazione non la tocca.
                        downloadedByUs = d.AlreadyPresent == false;
                        _states[key] = new ModelState(ModelStatus.Installed, d.SizeBytes);
                        break;
                    case DownloadCancelledEvent c when c.Key == key:
                        sawCancelled = true;
                        break;
                    case FatalEvent f:
                        fatal = f.Message;
                        break;
                    default:
                        return;
                }
            }
            Raise();
        });

        var done = Finish();
        lock (_gate)
        {
            // Finish toglie la voce sotto la stessa lock e solo dopo la fine del comando: se qui il
            // comando non e' finito, la voce aggiunta ora sara' tolta da lui.
            if (!task.Completion.IsCompleted) _downloads[key] = (task, done);
        }
        return done;

        async Task Finish()
        {
            var result = await task.Completion.ConfigureAwait(false);
            // Il registro (DownloadedModels) serve alla disinstallazione: anche le revisioni dei cataloghi di prima.
            if (sawDone && downloadedByUs) Record(selection, key, DownloadedModels.Add);
            lock (_gate)
            {
                _downloads.Remove(key);
                if (!sawDone)
                {
                    // Annullato o non riuscito: si torna a "non scaricato" (i pezzi gia' scaricati restano
                    // nella cache del motore e il prossimo download riparte da li').
                    // Se il motore ha risposto al comando, il modello di sicuro non e' scaricato; se non e'
                    // nemmeno partito resta quel che si sapeva prima.
                    var answered = fatal is not null || sawCancelled || sawStarted;
                    _states[key] = before.Status is ModelStatus.Installed or ModelStatus.Unsupported
                        ? before
                        : new ModelState(before.Status == ModelStatus.Unknown && !answered ? ModelStatus.Unknown : ModelStatus.NotInstalled);
                    if (!result.Cancelled && !sawCancelled)
                        _errors[key] = fatal ?? result.Error ?? UnexpectedStop;
                }
            }
            Raise();
        }
    }

    /// <summary>Annulla il download di quel modello: in attesa non parte, in corso il motore si ferma.</summary>
    public void Cancel(string key)
    {
        EngineTask? task;
        lock (_gate)
        {
            if (!_downloads.TryGetValue(key, out var d)) return;
            task = d.Task;
            if (_states.GetValueOrDefault(key)?.Status == ModelStatus.Downloading)
                _states[key] = _states[key] with { Status = ModelStatus.Cancelling };
        }
        _controller.CancelEngineTask(task);
        Raise();
    }

    /// <summary>
    /// Toglie dal disco la revisione del catalogo. Restituisce null se riuscito, altrimenti il messaggio
    /// per l'utente. canStart si ricontrolla quando il comando parte davvero (puo' aspettare un lotto):
    /// falso = non si rimuove. Una seconda richiesta per lo stesso modello restituisce la prima.
    /// </summary>
    public Task<string?> RemoveAsync(string key, Func<bool>? canStart = null)
    {
        lock (_gate)
        {
            if (_removals.TryGetValue(key, out var running)) return running;
            var removal = RemoveCore(key, canStart);
            if (!removal.IsCompleted) _removals[key] = removal;
            return removal;
        }
    }

    private async Task<string?> RemoveCore(string key, Func<bool>? canStart)
    {
        var (settings, selection) = _context();
        var before = StateOf(key);
        var removed = false;
        string? fatal = null;
        lock (_gate)
        {
            _errors.Remove(key);
            _states[key] = before with { Status = ModelStatus.Removing };
        }
        Raise();
        var start = Start(settings, ["rimuovi", key], selection);
        var task = _controller.RunEngineTask($"rimuovi {key}", onEvent =>
            canStart?.Invoke() == false ? throw new EngineStartRefusedException(InUseAtStart) : start(onEvent), ev =>
        {
            if (ev is ModelRemovedEvent r && r.Key == key) removed = true;
            else if (ev is FatalEvent f) fatal = f.Message;
        });
        var result = await task.Completion.ConfigureAwait(false);
        if (removed) Record(selection, key, DownloadedModels.Remove);
        string? error = null;
        lock (_gate)
        {
            _removals.Remove(key);
            if (removed) _states[key] = new ModelState(ModelStatus.NotInstalled);
            else
            {
                _states[key] = before;
                error = fatal ?? result.Error
                    ?? (result.Cancelled ? null : T("Impossibile rimuovere il modello. Dettagli nel log.", "Can't remove the model. See the log for details."));
                if (error is not null) _errors[key] = error;
            }
        }
        Raise();
        return error;
    }


    private Func<Action<EngineEvent>, IEngineRunner> Start(EngineSettings settings, IReadOnlyList<string> command, CatalogSelection selection)
    {
        var args = new List<string>(command);
        // Sempre il catalogo che l'app sta mostrando, incluso o scaricato: i comandi di gestione
        // sono nati con --catalogo, e cosi' chiavi e revisioni sono le stesse della pagina.
        if (selection.Path is { } path) args.AddRange(["--catalogo", path]);
        return onEvent => _startCommand(settings, args, onEvent);
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    private void Record(CatalogSelection selection, string key, Action<string, string, string> change)
    {
        if (_registryPath is not null && selection.Catalog.Models.FirstOrDefault(m => m.Key == key) is { } model)
            change(_registryPath, model.Repo, model.Revision);
    }
}

/// <summary>Le regole d'uso dei modelli nella pagina Impostazioni (pure, provate dai test).</summary>
public static class ModelRules
{
    /// <summary>Le qualita' (Bassa, Media, Alta) che usano quel modello, predefinito compreso.</summary>
    public static IReadOnlyList<string> UsedBy(EngineSettings settings, string key) =>
        ModelCatalog.Presets.Where(p => settings.ModelFor(p.Key) == key).Select(p => ModelCatalog.QualityName(p.Key)).ToList();

    /// <summary>
    /// I modelli da proporre per una qualita': solo quelli scaricati, piu' quello scelto ora anche se
    /// non scaricato (la scheda lo dice e offre di scaricarlo). Se il motore non ha detto quali sono
    /// scaricati, tutti quelli del selettore: meglio un elenco completo che uno vuoto.
    /// </summary>
    public static IReadOnlyList<ModelChoice> ChoicesFor(Catalog catalog, Func<string, bool> installed, bool statusKnown, string current,
        Func<string, bool>? removing = null) =>
        catalog.Choices.Where(c => c.Key == current || (!statusKnown || installed(c.Key)) && removing?.Invoke(c.Key) != true).ToList();
}
