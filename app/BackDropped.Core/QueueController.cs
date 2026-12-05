using System.ComponentModel;
using static BackDropped.Core.Lang;

namespace BackDropped.Core;

public sealed class QueueFinishedEventArgs(bool anyError) : EventArgs
{
    public bool AnyError { get; } = anyError;
}

/// <summary>Le righe di una tornata finita non ancora annunciate: fatte e annullate.</summary>
public sealed record FinishedRun(int Done, int Cancelled);

/// <summary>
/// Le righe non ancora annunciate di una tornata finita con errori: pronte, non riuscite per un
/// errore proprio della riga (<see cref="RowFailed"/>) e non riuscite perche' l'elaborazione non e'
/// andata a buon fine (<see cref="BatchFailed"/>, spiegate dall'avviso del lotto), annullate.
/// </summary>
public sealed record FailedRun(int Done, int RowFailed, int BatchFailed, int Cancelled);

/// <summary>
/// Come e' finito un comando del motore: Exit null se non e' mai partito (annullato in attesa o avvio fallito).
/// Error, se c'e', e' gia' una frase per l'utente; il testo tecnico e' nel log.
/// </summary>
public sealed record EngineTaskResult(EngineExit? Exit, bool Cancelled, string? Error);

/// <summary>
/// Un comando del motore che non e' un lotto di foto (gestione dei modelli, Fase 2e). Passa dalla
/// stessa coda dei lotti: vedi <see cref="QueueController.RunEngineTask"/>.
/// </summary>
public sealed class EngineTask
{
    internal EngineTask(string name, Func<Action<EngineEvent>, IEngineRunner> start, Action<EngineEvent> onEvent, bool isDownload,
        bool betweenBatches = false)
    {
        Name = name;
        IsDownload = isDownload;
        BetweenBatches = betweenBatches;
        Start = start;
        OnEvent = onEvent;
    }

    public string Name { get; }

    /// <summary>Un download (scarica): conta per la chiusura e per la riga di stato; «modelli» e «rimuovi» no.</summary>
    public bool IsDownload { get; }

    /// <summary>Parte appena il motore e' fermo, anche con altri lotti in coda: vedi <see cref="QueueController.RunEngineTask"/>.</summary>
    public bool BetweenBatches { get; }
    internal Func<Action<EngineEvent>, IEngineRunner> Start { get; }
    internal Action<EngineEvent> OnEvent { get; }
    internal IEngineRunner? Runner { get; set; }
    internal bool CancelRequested { get; set; }
    internal TaskCompletionSource<EngineTaskResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Termina a processo uscito (o subito, se annullato prima di partire); non fallisce mai.</summary>
    public Task<EngineTaskResult> Completion => Result.Task;
}

/// <summary>
/// Un comando che al momento di partire non deve piu' partire (per esempio il modello da rimuovere e'
/// tornato in uso): il messaggio e' gia' scritto per l'utente e arriva cosi' com'e'.
/// </summary>
public sealed class EngineStartRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// Orchestra la coda: un solo motore vivo alla volta, un lotto dopo l'altro. Non conosce la UI:
/// riceve un <see cref="SynchronizationContext"/> (null nei test) su cui porta gli eventi del motore.
/// Enqueue, SkipJob, CancelAll e Resume vanno chiamati dal thread del contesto <c>ui</c>. Dopo
/// ShutdownAsync nessun altro lotto parte, finche' Resume non riapre la coda.
/// </summary>
public sealed class QueueController : INotifyPropertyChanged
{
    public static string LoadingStatus => T("Preparazione… La prima foto richiede più tempo.", "Preparing… The first photo takes longer.");

    /// <summary>Le foto aspettano un download avviato dalle Impostazioni (mai due elaborazioni insieme).</summary>
    public static string WaitingForTaskStatus => T("In attesa della fine del download.", "Waiting for the download to finish.");

    /// <summary>Le foto aspettano un'altra operazione sui modelli (stato, rimozione), di solito pochi secondi.</summary>
    public static string WaitingForModelsStatus => T("In attesa della fine di un'operazione sui modelli.", "Waiting for a model operation to finish.");

    private readonly BatchQueue _queue;
    private readonly Func<Batch, IReadOnlyList<string>, Action<EngineEvent>, IEngineRunner> _startRunner;
    private readonly SynchronizationContext? _ui;

    // Con la UI tutto gira sul suo thread e la lock non costa nulla; senza UI (test) gli eventi
    // del motore arrivano da thread di lavoro mentre il test chiama Enqueue/SkipJob.
    // La lock copre anche la finestra in cui il motore emette eventi prima che startRunner
    // restituisca: gli eventi aspettano qui che _runner sia assegnato, e Skip/CancelAll
    // richiesti da altri thread in quella finestra vengono dopo, quindi non vanno persi.
    private readonly object _gate = new();
    private Batch? _current;
    private IEngineRunner? _runner;
    private bool _shuttingDown;
    // Comandi del motore (gestione dei modelli): partono solo a coda ferma, uno alla volta, e
    // mentre uno gira nessun lotto parte. Cosi' il motore vivo e' sempre al piu' uno.
    private readonly List<EngineTask> _pendingTasks = [];
    private EngineTask? _task;
    // Comandi che girano accanto ai lotti (il download del supporto NVIDIA: pip scrive solo in gpu.tmp,
    // nessun motore lo vede): partono subito e non fermano ne' lotti ne' altri comandi.
    private readonly List<EngineTask> _alongside = [];
    private bool _active;          // c'e' stato lavoro dall'ultimo Finished
    private bool _finishedPending;
    private bool _finishedAnyError;
    private int _finishedGeneration;   // cresce a ogni svuotamento: solo l'ultimo Finished conta
    private bool _lastBusy;
    private string? _lastStatus;
    // Le righe gia' contate in un "Fatto": il riepilogo parla solo dell'ultima tornata.
    private readonly HashSet<FileJob> _reported = [];

    public QueueController(BatchQueue queue,
        Func<Batch, IReadOnlyList<string>, Action<EngineEvent>, IEngineRunner> startRunner,
        SynchronizationContext? ui)
    {
        _queue = queue;
        _startRunner = startRunner;
        _ui = ui;
    }

    /// <summary>
    /// Dove scrivere il testo tecnico degli errori (l'app lo collega al suo log): all'utente va solo la frase
    /// in italiano con «Dettagli nel log.». Puo' essere chiamato da qualunque thread.
    /// </summary>
    public Action<string>? Log { get; set; }

    private void WriteLog(string text)
    {
        try { Log?.Invoke(text); }
        catch (Exception) { /* un log che non scrive non deve fermare la coda */ }
    }

    // Gli avvii falliti con un messaggio scritto per l'utente (Python assente, file delle impostazioni
    // rotto) lo mostrano cosi' com'e'; ogni altra eccezione resta nel log.
    private string StartFailureMessage(Exception ex, string what)
    {
        WriteLog(ex is SettingsFileException file ? $"{what}: {file.LogText}" : $"{what}: {ex}");
        return ex is FileNotFoundException or DirectoryNotFoundException or SettingsFileException or EngineStartRefusedException
            ? ex.Message
            : T("Impossibile avviare l'elaborazione. Dettagli nel log.", "Can't start processing. See the log for details.");
    }

    public static string UnexpectedStopMessage => T("L'elaborazione si è interrotta in modo imprevisto. Dettagli nel log.", "Processing stopped unexpectedly. See the log for details.");

    public bool IsBusy { get { lock (_gate) return _current is not null; } }

    public string? StatusLine
    {
        get { lock (_gate) return StatusLocked(); }
    }

    /// <summary>Un comando del motore in corso o in attesa, anche accanto ai lotti (la finestra non si chiude da sola sopra un download).</summary>
    public bool HasEngineTask { get { lock (_gate) return _task is not null || _pendingTasks.Count > 0 || _alongside.Count > 0; } }

    /// <summary>Un download in corso o in attesa, anche accanto ai lotti: non si chiude da soli e chiudendo si chiede conferma.</summary>
    public bool HasDownloadTask
    {
        get { lock (_gate) return _task is { IsDownload: true } || _pendingTasks.Any(t => t.IsDownload) || _alongside.Any(t => t.IsDownload); }
    }

    private string? StatusLocked() =>
        _current?.State == BatchState.Loading ? LoadingStatus
        : _current is null && _task is not null
            && _queue.Jobs.Any(j => j.Batch.State == BatchState.Queued && j.Status == JobStatus.Waiting)
            ? (_task.IsDownload ? WaitingForTaskStatus : WaitingForModelsStatus)
        : null;

    /// <summary>
    /// Mette in coda un comando del motore (gestione dei modelli). Parte solo quando nessun lotto e'
    /// in corso o in attesa e nessun altro comando gira; mentre gira, i lotti nuovi lo aspettano.
    /// Con <paramref name="alongsideBatches"/> invece parte subito e gira accanto a lotti e comandi, senza
    /// fermarli: solo per un processo che non e' un motore e non tocca niente che un motore usi (pip in gpu.tmp).
    /// Con <paramref name="betweenBatches"/> il comando passa davanti ai lotti ancora in coda: parte appena il
    /// motore e' fermo (tra un lotto e l'altro), cosi' un flusso continuo di foto non lo rimanda all'infinito.
    /// Solo per comandi di pochi secondi (lo scambio gpu.tmp → gpu del supporto NVIDIA).
    /// Gli eventi arrivano sul contesto <c>ui</c>. Dopo ShutdownAsync il comando finisce subito annullato.
    /// </summary>
    public EngineTask RunEngineTask(string name, Func<Action<EngineEvent>, IEngineRunner> start, Action<EngineEvent> onEvent,
        bool isDownload = false, bool alongsideBatches = false, bool betweenBatches = false)
    {
        var task = new EngineTask(name, start, onEvent, isDownload, betweenBatches);
        lock (_gate)
        {
            if (_shuttingDown)
            {
                task.Result.TrySetResult(new EngineTaskResult(null, true, null));
                return task;
            }
            if (alongsideBatches) StartAlongside(task);
            else
            {
                _pendingTasks.Add(task);
                TryStartNext();
            }
        }
        Notify();
        return task;
    }

    // Con la lock presa.
    private void StartAlongside(EngineTask task)
    {
        _alongside.Add(task);
        try
        {
            task.Runner = task.Start(ev => Dispatch(() => task.OnEvent(ev)));
        }
        catch (Exception ex)
        {
            _alongside.Remove(task);
            task.Result.TrySetResult(new EngineTaskResult(null, false, StartFailureMessage(ex, $"Avvio del comando «{task.Name}» non riuscito")));
            return;
        }
        var runner = task.Runner;
        _ = runner.Completion.ContinueWith(
            t => Dispatch(() => OnAlongsideExit(task, t)),
            TaskScheduler.Default);
    }

    private void OnAlongsideExit(EngineTask task, Task<EngineExit> completion)
    {
        lock (_gate)
        {
            _alongside.Remove(task);
            task.Result.TrySetResult(completion.IsCompletedSuccessfully
                ? new EngineTaskResult(completion.Result, task.CancelRequested, null)
                : new EngineTaskResult(null, task.CancelRequested, TaskExitMessage(task, completion)));
        }
        Notify();
    }

    /// <summary>In attesa: non parte piu'. In corso: «cancel» al motore, che conferma ed esce.</summary>
    public void CancelEngineTask(EngineTask task)
    {
        lock (_gate)
        {
            if (_pendingTasks.Remove(task))
                task.Result.TrySetResult(new EngineTaskResult(null, true, null));
            else if (_task == task || _alongside.Contains(task))
            {
                task.CancelRequested = true;
                task.Runner?.CancelAll();
            }
        }
        Notify();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<QueueFinishedEventArgs>? Finished;

    public void Enqueue(LaunchRequest request)
    {
        lock (_gate)
        {
            var result = _queue.Enqueue(request);
            foreach (var old in result.Superseded)
            {
                // Un job superato nel lotto in corso e' gia' nell'elenco del motore: va saltato per
                // indice. Quelli di lotti ancora in coda non sono mai stati passati al motore.
                if (old.Batch == _current && old.Index >= 0)
                    _runner?.Skip(old.Index);
            }
            if (result.Added is not null) _active = true;
            TryStartNext();
        }
        Notify();
    }

    public void SkipJob(FileJob job)
    {
        lock (_gate)
        {
            if (job.Status == JobStatus.Waiting && job.Batch.State == BatchState.Queued)
            {
                job.Status = JobStatus.Cancelled;
                job.Batch.RemoveJob(job);
            }
            else if (job.Status is JobStatus.Waiting or JobStatus.Running && job.Index >= 0 && job.Batch == _current)
            {
                job.Status = JobStatus.Cancelling;
                _runner?.Skip(job.Index);
            }
        }
        Notify();
    }

    /// <summary>
    /// La tornata da annunciare col "Fatto", decisa dallo stato della coda e non dall'evento
    /// <see cref="Finished"/>: chi la chiede in ritardo (la finestra, chiusa la domanda di chiusura
    /// con Continua) ha la stessa risposta di chi la chiede a Finished, qualunque sia l'ordine.
    /// Null se la coda non e' finita (motore vivo o lavoro in attesa) o se c'e' un errore: allora
    /// nulla viene segnato. Altrimenti le righe non ancora annunciate diventano annunciate e
    /// vengono contate; una seconda chiamata non le riconta (Done 0).
    /// </summary>
    public FinishedRun? TakeFinishedRun()
    {
        lock (_gate)
        {
            if (_current is not null || _active || _queue.HasErrors) return null;
            int done = 0, cancelled = 0;
            foreach (var job in _queue.Jobs)
            {
                if (!_reported.Add(job)) continue;
                if (job.Status == JobStatus.Done) done++;
                else if (job.Status == JobStatus.Cancelled) cancelled++;
            }
            return new FinishedRun(done, cancelled);
        }
    }

    /// <summary>
    /// Come <see cref="TakeFinishedRun"/> ma per una tornata con errori: null se la coda non e' ferma o non
    /// ci sono errori; altrimenti conta (e segna come annunciate) solo le righe non ancora annunciate, cosi'
    /// un errore vecchio non si riannuncia in una tornata successiva.
    /// </summary>
    public FailedRun? TakeFailedRun()
    {
        lock (_gate)
        {
            if (_current is not null || _active || !_queue.HasErrors) return null;
            int done = 0, rowFailed = 0, batchFailed = 0, cancelled = 0;
            foreach (var job in _queue.Jobs)
            {
                if (job.Status == JobStatus.Error)
                {
                    if (!_reported.Add(job)) continue;
                    // Una riga scartata all'accodamento non e' nel lotto: il fallimento del lotto non e' suo.
                    if (job.Batch.ErrorMessage is null || job.OutsideBatch) rowFailed++; else batchFailed++;
                }
            }
            if (rowFailed + batchFailed == 0) return null;
            foreach (var job in _queue.Jobs)
            {
                if (job.Status == JobStatus.Done && _reported.Add(job)) done++;
                else if (job.Status == JobStatus.Cancelled && _reported.Add(job)) cancelled++;
            }
            return new FailedRun(done, rowFailed, batchFailed, cancelled);
        }
    }

    /// <summary>Fa avanzare col tempo la barra dei file in lavorazione (vedi BatchQueue.Tick).</summary>
    public bool Tick()
    {
        lock (_gate) return _queue.Tick();
    }

    public void CancelAll()
    {
        lock (_gate) CancelAllLocked();
        Notify();
    }

    public async Task ShutdownAsync()
    {
        Task<EngineExit>? exit;
        Task<EngineTaskResult>? taskExit;
        List<Task<EngineTaskResult>> alongsideExits;
        lock (_gate)
        {
            // Dopo la chiusura non deve partire nessun altro lotto ne' comando.
            _shuttingDown = true;
            CancelAllLocked();
            exit = _runner?.Completion;
            foreach (var pending in _pendingTasks)
                pending.Result.TrySetResult(new EngineTaskResult(null, true, null));
            _pendingTasks.Clear();
            if (_task is { } running)
            {
                running.CancelRequested = true;
                running.Runner?.CancelAll();
            }
            taskExit = _task?.Completion;
            foreach (var alongside in _alongside)
            {
                alongside.CancelRequested = true;
                alongside.Runner?.CancelAll();
            }
            alongsideExits = _alongside.Select(t => t.Completion).ToList();
        }
        Notify();
        if (exit is not null)
        {
            try { await exit; } catch (Exception) { /* l'errore lo gestisce OnExit */ }
        }
        if (taskExit is not null) await taskExit;
        await Task.WhenAll(alongsideExits);
    }

    /// <summary>
    /// Riapre la coda dopo <see cref="ShutdownAsync"/>: e' arrivato lavoro nuovo durante la chiusura
    /// e l'app resta aperta invece di chiudersi (R12). Parte subito cio' che e' in coda, sempre un
    /// motore alla volta: se quello vecchio non e' ancora uscito, il prossimo aspetta lui.
    /// </summary>
    public void Resume()
    {
        lock (_gate)
        {
            _shuttingDown = false;
            TryStartNext();
        }
        Notify();
    }

    private void CancelAllLocked()
    {
        foreach (var job in _queue.Jobs.ToList())
        {
            if (job.Batch.State == BatchState.Queued && job.Status == JobStatus.Waiting)
                job.Status = JobStatus.Cancelled;
            // Anche i file in attesa del lotto vivo: il motore li confermera' con file_cancelled,
            // e intanto la riga deve dire Annullamento…, non In attesa.
            else if (job.Batch == _current && job.Status is JobStatus.Running or JobStatus.Waiting)
                job.Status = JobStatus.Cancelling;
        }
        _runner?.CancelAll();
    }

    // Da chiamare con la lock presa. Avvia il lotto successivo solo se nessun motore e' vivo; a coda
    // ferma, il primo comando in attesa.
    private void TryStartNext()
    {
        while (_current is null && _task is null && !_shuttingDown)
        {
            // Motore fermo tra due lotti: un comando di pochi secondi (lo scambio NVIDIA) passa avanti alle foto.
            if (_pendingTasks.Any(t => t.BetweenBatches))
            {
                StartNextTask(betweenBatchesOnly: true);
                continue;
            }
            var batch = _queue.NextQueued();
            if (batch is null)
            {
                if (_active)
                {
                    _active = false;
                    _finishedPending = true;
                    _finishedAnyError = _queue.HasErrors;
                    _finishedGeneration++;
                }
                StartNextTask();
                return;
            }

            var files = _queue.Start(batch);
            _current = batch;
            IEngineRunner runner;
            try
            {
                runner = _startRunner(batch, files, ev => Dispatch(() => OnEvent(batch, ev)));
            }
            catch (Exception ex)
            {
                // Qualunque errore di avvio (Python assente, log o elenco non scrivibili, Process.Start):
                // nessun processo e' vivo, quindi _current va azzerato o la coda resterebbe bloccata.
                // Il lotto fallisce e si passa al prossimo.
                _queue.FailRemaining(batch, StartFailureMessage(ex, "Avvio dell'elaborazione non riuscito"));
                _current = null;
                continue;
            }

            _runner = runner;
            _ = runner.Completion.ContinueWith(
                t => Dispatch(() => OnExit(batch, runner, t)),
                TaskScheduler.Default);
        }
    }

    // Con la lock presa, coda ferma e nessun motore vivo.
    private void StartNextTask(bool betweenBatchesOnly = false)
    {
        while (_task is null && _pendingTasks.Count > 0)
        {
            // Prima i comandi che passano avanti ai lotti, poi gli altri in ordine di arrivo.
            var index = _pendingTasks.FindIndex(t => t.BetweenBatches);
            if (index < 0)
            {
                if (betweenBatchesOnly) return;
                index = 0;
            }
            var task = _pendingTasks[index];
            _pendingTasks.RemoveAt(index);
            _task = task;
            try
            {
                // Gli eventi del comando vanno a chi l'ha chiesto, fuori dalla lock del controller.
                task.Runner = task.Start(ev => Dispatch(() => task.OnEvent(ev)));
            }
            catch (Exception ex)
            {
                // Nessun processo vivo: il comando finisce con l'errore e si passa al prossimo.
                _task = null;
                task.Result.TrySetResult(new EngineTaskResult(null, false, StartFailureMessage(ex, $"Avvio del comando «{task.Name}» non riuscito")));
                continue;
            }
            var runner = task.Runner;
            _ = runner.Completion.ContinueWith(
                t => Dispatch(() => OnTaskExit(task, t)),
                TaskScheduler.Default);
        }
    }

    private string TaskExitMessage(EngineTask task, Task<EngineExit> completion)
    {
        WriteLog($"Comando «{task.Name}» interrotto: {completion.Exception?.GetBaseException()}");
        return UnexpectedStopMessage;
    }

    private void OnTaskExit(EngineTask task, Task<EngineExit> completion)
    {
        lock (_gate)
        {
            if (_task == task) _task = null;
            task.Result.TrySetResult(completion.IsCompletedSuccessfully
                ? new EngineTaskResult(completion.Result, task.CancelRequested, null)
                : new EngineTaskResult(null, task.CancelRequested, TaskExitMessage(task, completion)));
            TryStartNext();
        }
        Notify();
    }

    private void OnEvent(Batch batch, EngineEvent ev)
    {
        // Niente try/catch: un'eccezione nostra non va nascosta.
        lock (_gate)
        {
            _queue.Apply(batch, ev);
            // Il messaggio del motore e' piu' utile del generico "si e' chiuso": va su ogni riga aperta.
            if (ev is FatalEvent fatal) _queue.FailRemaining(batch, fatal.Message);
        }
        Notify();
    }

    private void OnExit(Batch batch, IEngineRunner runner, Task<EngineExit> completion)
    {
        lock (_gate)
        {
            if (completion.IsCompletedSuccessfully)
            {
                var exit = completion.Result;
                batch.LogPath = exit.LogPath;
                // Con un fatal il lotto ha gia' il messaggio del motore: non lo si sovrascrive.
                if (!exit.SawDone && batch.ErrorMessage is null)
                    _queue.FailRemaining(batch, UnexpectedStopMessage);
            }
            else if (batch.ErrorMessage is null)
            {
                WriteLog($"Elaborazione interrotta: {completion.Exception?.GetBaseException()}");
                _queue.FailRemaining(batch, UnexpectedStopMessage);
            }

            if (_runner == runner) _runner = null;
            _current = null;
            TryStartNext();
        }
        Notify();
    }

    private void Dispatch(Action action)
    {
        if (_ui is null) action();
        else _ui.Post(_ => action(), null);
    }

    // Finished arriva un salto di dispatcher dopo lo svuotamento: nel frattempo puo' essere
    // arrivata una richiesta nuova (DrainPending gia' in coda), con un lotto ora in corso.
    // Consegnarlo lo stesso farebbe partire il conto alla rovescia e chiudere l'app sul lavoro
    // nuovo. Vale solo se la coda e' ancora ferma e nessuno svuotamento piu' recente lo sostituisce.
    private bool StillFinished(int generation)
    {
        lock (_gate) return _current is null && !_active && generation == _finishedGeneration;
    }

    // Fuori dalla lock: i gestori degli eventi non devono poter bloccare il controller.
    private void Notify()
    {
        bool busyChanged, statusChanged, raiseFinished, anyError;
        int generation;
        lock (_gate)
        {
            var busy = _current is not null;
            var status = StatusLocked();
            busyChanged = busy != _lastBusy;
            statusChanged = status != _lastStatus;
            _lastBusy = busy;
            _lastStatus = status;
            raiseFinished = _finishedPending;
            anyError = _finishedAnyError;
            generation = _finishedGeneration;
            _finishedPending = false;
        }
        if (!busyChanged && !statusChanged && !raiseFinished) return;

        Dispatch(() =>
        {
            if (busyChanged) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBusy)));
            if (statusChanged) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusLine)));
            if (raiseFinished && StillFinished(generation)) Finished?.Invoke(this, new QueueFinishedEventArgs(anyError));
        });
    }
}
