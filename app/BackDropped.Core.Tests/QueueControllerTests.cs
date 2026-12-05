using System.Collections.Concurrent;

namespace BackDropped.Core.Tests;

public sealed class QueueControllerTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly string _logDir = Path.Combine(Path.GetTempPath(), "rb-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_logDir, true); } catch (IOException) { }
    }

    /// <summary>
    /// Runner che conta quelli vivi. Il decremento avviene PRIMA che Completion termini per chi
    /// ascolta il wrapper: cosi' il controller non puo' avviare il lotto successivo prima che il
    /// contatore sia sceso, e un massimo di 2 indicherebbe un vero bug e non una gara del test.
    /// </summary>
    private sealed class TrackingRunner : IEngineRunner
    {
        private readonly IEngineRunner _inner;
        public TrackingRunner(IEngineRunner inner, Func<Task<EngineExit>, Task<EngineExit>> onExit)
        {
            _inner = inner;
            Completion = onExit(inner.Completion);
        }
        public void Skip(int index) => _inner.Skip(index);
        public void CancelAll() => _inner.CancelAll();
        public Task<EngineExit> Completion { get; }
    }

    private sealed class Harness
    {
        private readonly QueueControllerTests _owner;
        private readonly string[] _scenarios;
        private int _alive, _max, _starts;
        public readonly ConcurrentQueue<(int Start, EngineEvent Event)> Events = new();
        public readonly BatchQueue Queue = new();
        public QueueController Controller = null!;
        public readonly TaskCompletionSource<bool> FirstFileStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> FinishedRaised = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int FinishedCount;
        public bool FinishedAnyError;
        public readonly ConcurrentQueue<string> LogLines = new();
        public int MaxAlive => Volatile.Read(ref _max);
        public int Alive => Volatile.Read(ref _alive);
        public int Starts => Volatile.Read(ref _starts);

        public Harness(QueueControllerTests owner, string[] scenarios, string? python = null, Func<int, Exception?>? startFailure = null)
        {
            _owner = owner;
            _scenarios = scenarios;
            Controller = new QueueController(Queue, (batch, files, onEvent) =>
            {
                var n = Interlocked.Increment(ref _starts) - 1;
                if (startFailure?.Invoke(n) is { } failure) throw failure;
                var settings = TestEngine.Settings(_scenarios[Math.Min(n, _scenarios.Length - 1)], _owner._logDir, python);
                var alive = Interlocked.Increment(ref _alive);
                int seen;
                while (alive > (seen = Volatile.Read(ref _max)))
                    if (Interlocked.CompareExchange(ref _max, alive, seen) == seen) break;
                try
                {
                    var runner = EngineRunner.Start(settings, batch.Preset, files, ev =>
                    {
                        Events.Enqueue((n, ev));
                        if (n == 0 && ev is FileStartEvent) FirstFileStarted.TrySetResult(true);
                        onEvent(ev);
                    });
                    return new TrackingRunner(runner, async c =>
                    {
                        try { return await c; }
                        finally { Interlocked.Decrement(ref _alive); }
                    });
                }
                catch
                {
                    Interlocked.Decrement(ref _alive);
                    throw;
                }
            }, null) { Log = LogLines.Enqueue };
            Controller.Finished += (_, e) =>
            {
                Interlocked.Increment(ref FinishedCount);
                FinishedAnyError = e.AnyError;
                FinishedRaised.TrySetResult(true);
            };
        }

        public async Task WaitFinished() => await Wait(FinishedRaised.Task, "la coda non e' terminata entro 30 s");
    }

    private static async Task Wait(Task task, string message)
    {
        var done = await Task.WhenAny(task, Task.Delay(Timeout));
        Assert.True(done == task, message);
        await task;
    }

    [Fact]
    public async Task TwoRequests_RunSequentially_NeverTwoAlive()
    {
        var h = new Harness(this, ["ok"]);
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg"]));
        h.Controller.Enqueue(new LaunchRequest("alta", ["c.jpg", "d.jpg"]));
        await h.WaitFinished();

        Assert.Equal(1, h.MaxAlive);
        Assert.Equal(2, h.Starts);
        Assert.Equal(4, h.Queue.Jobs.Count(j => j.Status == JobStatus.Done));
        Assert.False(h.Controller.IsBusy);
        Assert.False(h.FinishedAnyError);
    }

    [Fact]
    public async Task EnqueueWhileRunning_SupersedesWaitingInRunningBatch_SendsSkip()
    {
        // "hold": il motore tiene a.jpg in lavorazione finche' non riceve un comando (qui lo skip), cosi' b e'
        // ancora in attesa quando arriva la seconda richiesta, anche se l'evento arriva tardi al test.
        var h = new Harness(this, ["hold", "ok"]);
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg", "c.jpg"]));
        await Wait(h.FirstFileStarted.Task, "il primo file non e' partito");
        var b = h.Queue.Jobs.Single(j => j.InputPath == "b.jpg");
        Assert.Equal(JobStatus.Waiting, b.Status);

        // Stesso file con un altro preset: il job b, ancora in attesa nel lotto in corso, viene superato.
        h.Controller.Enqueue(new LaunchRequest("alta", ["b.jpg"]));
        Assert.DoesNotContain(b, h.Queue.Jobs);
        await h.WaitFinished();

        // Il motore ha ricevuto "skip 1" e lo ha confermato con file_cancelled per quell'indice.
        Assert.Contains(h.Events, e => e.Start == 0 && e.Event is FileCancelledEvent { Index: 1 });
        Assert.DoesNotContain(b, h.Queue.Jobs);
        Assert.Equal(JobStatus.Done, h.Queue.Jobs.Single(j => j.InputPath == "a.jpg").Status);
        Assert.Equal(JobStatus.Done, h.Queue.Jobs.Single(j => j.InputPath == "c.jpg").Status);
        var rerun = h.Queue.Jobs.Single(j => j.InputPath == "b.jpg");
        Assert.Equal("alta", rerun.Preset);
        Assert.Equal(JobStatus.Done, rerun.Status);
        Assert.Equal(1, h.MaxAlive);
    }

    [Fact]
    public async Task Crash_FailsRemainingAndStartsNextBatch()
    {
        var h = new Harness(this, ["crash", "ok"]);
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg"]));
        h.Controller.Enqueue(new LaunchRequest("alta", ["c.jpg"]));
        await h.WaitFinished();

        var a = h.Queue.Jobs.Single(j => j.InputPath == "a.jpg");
        Assert.Equal(JobStatus.Error, a.Status);
        Assert.Equal("L'elaborazione si è interrotta in modo imprevisto.", a.ErrorMessage);
        Assert.Equal("L'elaborazione si è interrotta in modo imprevisto. Dettagli nel log.", a.Batch.ErrorMessage);
        Assert.Equal(JobStatus.Error, h.Queue.Jobs.Single(j => j.InputPath == "b.jpg").Status);
        Assert.Equal(JobStatus.Done, h.Queue.Jobs.Single(j => j.InputPath == "c.jpg").Status);
        Assert.True(h.FinishedAnyError);
        Assert.Equal(1, h.MaxAlive);
    }

    [Fact]
    public async Task MissingPython_FailsBatchWithPath()
    {
        var missing = Path.Combine(_logDir, "non-esiste", "python.exe");
        var h = new Harness(this, ["ok"], missing);
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        await h.WaitFinished();

        var job = h.Queue.Jobs.Single();
        Assert.Equal(JobStatus.Error, job.Status);
        Assert.Equal("Python non trovato in " + missing + ".", job.ErrorMessage);
        Assert.Equal($"Python non trovato in {missing}. Controlla il percorso in Impostazioni > Avanzate.", job.Batch.ErrorMessage);
        Assert.False(h.Controller.IsBusy);
        Assert.True(h.FinishedAnyError);
    }

    [Fact]
    public async Task CancelAll_CancelsQueuedAndRunning()
    {
        var h = new Harness(this, ["slow"]);
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg"]));
        h.Controller.Enqueue(new LaunchRequest("alta", ["c.jpg", "d.jpg"]));
        await Wait(h.FirstFileStarted.Task, "il primo file non e' partito");

        h.Controller.CancelAll();
        await h.WaitFinished();

        Assert.All(h.Queue.Jobs, j => Assert.Equal(JobStatus.Cancelled, j.Status));
        Assert.Equal(1, h.Starts);
        Assert.False(h.Controller.IsBusy);
    }

    [Fact]
    public async Task Finished_RaisedOnce_WithAnyError()
    {
        var h = new Harness(this, ["crash", "ok"]);
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        h.Controller.Enqueue(new LaunchRequest("alta", ["b.jpg"]));
        await h.WaitFinished();
        // Chiude e aspetta: se ci fosse un secondo Finished in arrivo sarebbe gia' scattato.
        await h.Controller.ShutdownAsync();

        Assert.Equal(1, h.FinishedCount);
        Assert.True(h.FinishedAnyError);
    }

    [Fact]
    public async Task ShutdownAsync_WaitsForEngineExit()
    {
        var h = new Harness(this, ["slow"]);
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg", "c.jpg"]));
        await Wait(h.FirstFileStarted.Task, "il primo file non e' partito");

        await Wait(h.Controller.ShutdownAsync(), "la chiusura non e' terminata entro 30 s");

        Assert.Equal(0, h.Alive);
    }

    [Fact]
    public async Task Fatal_FailsBatchWithEngineMessage()
    {
        var h = new Harness(this, ["fatal"]);
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg"]));
        await h.WaitFinished();

        var batch = h.Queue.Jobs[0].Batch;
        Assert.Equal("lotto non avviabile", batch.ErrorMessage);
        Assert.All(h.Queue.Jobs, j =>
        {
            Assert.Equal(JobStatus.Error, j.Status);
            Assert.Equal("lotto non avviabile", j.ErrorMessage);
        });
    }

    [Fact]
    public async Task StartFailure_BadSettingsFile_ShowsTheShortMessage_AndLogsThePath()
    {
        var path = Path.Combine(_logDir, "rotto.json");
        var h = new Harness(this, ["ok"], startFailure: _ => new SettingsFileException(path, new InvalidOperationException("valore sbagliato")));
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        await h.WaitFinished();

        Assert.Equal(SettingsFileException.UserMessage, h.Queue.Jobs.Single().Batch.ErrorMessage);
        Assert.Contains(h.LogLines, l => l.Contains(path) && l.Contains("valore sbagliato"));
    }

    [Fact]
    public async Task StartFailure_GenericInvalidOperation_NeverShowsItsOwnText()
    {
        var h = new Harness(this, ["ok"], startFailure: _ => new InvalidOperationException("testo tecnico"));
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        await h.WaitFinished();

        var message = h.Queue.Jobs.Single().Batch.ErrorMessage;
        Assert.Equal("Impossibile avviare l'elaborazione. Dettagli nel log.", message);
        Assert.Contains(h.LogLines, l => l.Contains("testo tecnico"));
    }

    [Fact]
    public async Task StartFailure_OtherThanMissingPython_FailsBatchAndRunsNext()
    {
        var h = new Harness(this, ["ok"], startFailure: n => n == 1 ? new UnauthorizedAccessException("accesso negato") : null);
        // Il primo lotto parte (e gira in modo asincrono): il secondo fallisce all'avvio, il terzo deve partire lo stesso.
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        h.Controller.Enqueue(new LaunchRequest("alta", ["b.jpg"]));
        h.Controller.Enqueue(new LaunchRequest("bassa", ["c.jpg"]));
        await h.WaitFinished();

        Assert.Equal(JobStatus.Done, h.Queue.Jobs.Single(j => j.InputPath == "a.jpg").Status);
        var b = h.Queue.Jobs.Single(j => j.InputPath == "b.jpg");
        Assert.Equal(JobStatus.Error, b.Status);
        Assert.Equal("Impossibile avviare l'elaborazione.", b.ErrorMessage);
        // All'utente la frase breve; il testo dell'eccezione e' nel log.
        Assert.Equal("Impossibile avviare l'elaborazione. Dettagli nel log.", b.Batch.ErrorMessage);
        Assert.DoesNotContain("accesso negato", b.Batch.ErrorMessage);
        Assert.Contains(h.LogLines, l => l.Contains("accesso negato"));
        Assert.Equal(JobStatus.Done, h.Queue.Jobs.Single(j => j.InputPath == "c.jpg").Status);
        Assert.False(h.Controller.IsBusy);
        Assert.Null(h.Controller.StatusLine);
        Assert.True(h.FinishedAnyError);
    }

    // Motore che non risponde mai: lo stato delle righe subito dopo CancelAll e' deterministico.
    private sealed class SilentRunner : IEngineRunner
    {
        public readonly List<string> Commands = [];
        public void Skip(int index) => Commands.Add($"skip {index}");
        public void CancelAll() => Commands.Add("cancel");
        public Task<EngineExit> Completion { get; } = new TaskCompletionSource<EngineExit>().Task;
    }

    [Fact]
    public void CancelAll_MarksWaitingJobsOfRunningBatchAsCancelling()
    {
        var runner = new SilentRunner();
        var queue = new BatchQueue();
        var controller = new QueueController(queue, (_, _, _) => runner, null);
        controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg"]));
        controller.Enqueue(new LaunchRequest("alta", ["c.jpg"]));
        var a = queue.Jobs.Single(j => j.InputPath == "a.jpg");
        a.Status = JobStatus.Running;

        controller.CancelAll();

        // Il lotto vivo: tutte le righe aperte aspettano la conferma del motore.
        Assert.Equal(JobStatus.Cancelling, a.Status);
        Assert.Equal(JobStatus.Cancelling, queue.Jobs.Single(j => j.InputPath == "b.jpg").Status);
        // Il lotto in coda non e' mai partito: annullato subito.
        Assert.Equal(JobStatus.Cancelled, queue.Jobs.Single(j => j.InputPath == "c.jpg").Status);
        Assert.Equal(["cancel"], runner.Commands);
    }

    // Contesto "UI" finto: i Post restano in coda finche' il test non li esegue con Pump, cosi'
    // il salto di dispatcher fra lo svuotamento della coda e la consegna di Finished e' deterministico.
    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _posted = new();
        public override void Post(SendOrPostCallback d, object? state) => _posted.Enqueue((d, state));
        public override void Send(SendOrPostCallback d, object? state) => d(state);
        public bool HasWork => !_posted.IsEmpty;

        // Un giro solo, come un dispatcher: cio' che viene postato durante il giro resta per il prossimo.
        public void Pump()
        {
            for (var n = _posted.Count; n > 0 && _posted.TryDequeue(out var item); n--) item.Callback(item.State);
        }

        // Le uscite del motore arrivano da un thread del pool: si aspetta che il loro Post sia in coda.
        public async Task WaitForWork()
        {
            var until = DateTime.UtcNow + Timeout;
            while (!HasWork)
            {
                Assert.True(DateTime.UtcNow < until, "nessun Post arrivato dal motore");
                await Task.Delay(10);
            }
        }
    }

    private sealed class ControllableRunner : IEngineRunner
    {
        public readonly TaskCompletionSource<EngineExit> Exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<string> Files { get; init; } = [];
        public readonly List<string> Commands = [];
        public void Skip(int index) { lock (Commands) Commands.Add($"skip {index}"); }
        public void CancelAll() { lock (Commands) Commands.Add("cancel"); }
        public Task<EngineExit> Completion => Exit.Task;
    }

    // Controller con runner comandati a mano, senza contesto UI: le uscite arrivano dal pool.
    private static (QueueController Controller, BatchQueue Queue, List<ControllableRunner> Runners) Manual()
    {
        var runners = new List<ControllableRunner>();
        var queue = new BatchQueue();
        var controller = new QueueController(queue, (_, files, _) =>
        {
            var r = new ControllableRunner { Files = files };
            lock (runners) runners.Add(r);
            return r;
        }, null);
        return (controller, queue, runners);
    }

    private static async Task WaitUntil(Func<bool> condition, string message)
    {
        var until = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, message);
            await Task.Delay(10);
        }
    }

    [Fact]
    public void SkipJob_WaitingInQueuedBatch_CancelledAndNoCommandToEngine()
    {
        var (controller, queue, runners) = Manual();
        controller.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        controller.Enqueue(new LaunchRequest("alta", ["c.jpg", "d.jpg"]));
        var c = queue.Jobs.Single(j => j.InputPath == "c.jpg");

        controller.SkipJob(c);

        Assert.Equal(JobStatus.Cancelled, c.Status);
        Assert.DoesNotContain(c, c.Batch.Jobs);
        // Il motore vivo non sa nulla di quel lotto: nessun comando.
        Assert.Empty(runners[0].Commands);
    }

    [Fact]
    public async Task SkipJob_WaitingInQueuedBatch_NextBatchGetsOnlyTheOthers()
    {
        var (controller, queue, runners) = Manual();
        controller.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        controller.Enqueue(new LaunchRequest("alta", ["c.jpg", "d.jpg"]));
        controller.SkipJob(queue.Jobs.Single(j => j.InputPath == "c.jpg"));

        runners[0].Exit.SetResult(new EngineExit(0, true, "log"));
        await WaitUntil(() => { lock (runners) return runners.Count == 2; }, "il secondo lotto non e' partito");

        Assert.Equal(["d.jpg"], runners[1].Files);
    }

    [Fact]
    public void SkipJob_InCurrentBatch_CancellingAndSkipSent()
    {
        var (controller, queue, runners) = Manual();
        controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg"]));
        var a = queue.Jobs.Single(j => j.InputPath == "a.jpg");
        var b = queue.Jobs.Single(j => j.InputPath == "b.jpg");
        a.Status = JobStatus.Running;

        controller.SkipJob(a);
        controller.SkipJob(b);

        Assert.Equal(JobStatus.Cancelling, a.Status);
        Assert.Equal(JobStatus.Cancelling, b.Status);
        Assert.Equal(["skip 0", "skip 1"], runners[0].Commands);
    }

    [Fact]
    public async Task Resume_AfterShutdown_StartsWhatArrivedMeanwhile_OneEngineAtATime()
    {
        var (controller, queue, runners) = Manual();
        controller.Enqueue(new LaunchRequest("veloce", ["a.jpg"]));
        var shutdown = controller.ShutdownAsync();
        Assert.Equal(["cancel"], runners[0].Commands);

        // Durante la chiusura nessun lotto parte.
        controller.Enqueue(new LaunchRequest("veloce", ["b.jpg"]));
        runners[0].Exit.SetResult(new EngineExit(1, true, "log"));
        await shutdown;
        await WaitUntil(() => !controller.IsBusy, "il controller e' ancora occupato");
        Assert.Single(runners);

        // Ripresa (R12): il lotto arrivato nel frattempo parte.
        controller.Resume();
        Assert.Equal(2, runners.Count);
        Assert.Equal(["b.jpg"], runners[1].Files);
        Assert.True(controller.IsBusy);

        // E la coda torna normale: il successivo aspetta il motore vivo.
        controller.Enqueue(new LaunchRequest("veloce", ["c.jpg"]));
        Assert.Equal(2, runners.Count);
        Assert.Equal(JobStatus.Waiting, queue.Jobs.Single(j => j.InputPath == "c.jpg").Status);
    }

    [Fact]
    public async Task TakeFailedRun_CountsOnlyTheRowsOfThisRun()
    {
        var (controller, queue, runners) = Manual();
        controller.Enqueue(new LaunchRequest("veloce", ["a.jpg", "b.jpg", "c.jpg"]));
        queue.Jobs.Single(j => j.InputPath == "a.jpg").Status = JobStatus.Done;
        var b = queue.Jobs.Single(j => j.InputPath == "b.jpg");
        b.Status = JobStatus.Error;
        queue.Jobs.Single(j => j.InputPath == "c.jpg").Status = JobStatus.Done;

        // Col motore vivo niente da annunciare.
        Assert.Null(controller.TakeFailedRun());
        runners[0].Exit.SetResult(new EngineExit(0, true, "log"));
        await WaitUntil(() => !controller.IsBusy, "il controller e' ancora occupato");

        // Un errore della riga (non del lotto): 1 non riuscita, 2 pronte.
        Assert.Equal(new FailedRun(2, 1, 0, 0), controller.TakeFailedRun());
        // Annunciata una volta sola, e un errore vecchio non si riannuncia.
        Assert.Null(controller.TakeFailedRun());

        controller.Enqueue(new LaunchRequest("veloce", ["d.jpg"]));
        queue.Jobs.Single(j => j.InputPath == "d.jpg").Status = JobStatus.Done;
        runners[1].Exit.SetResult(new EngineExit(0, true, "log"));
        await WaitUntil(() => !controller.IsBusy, "il controller e' ancora occupato");
        Assert.Null(controller.TakeFailedRun());
    }

    [Fact]
    public async Task TakeFailedRun_BatchLevelErrorsAreCountedApart()
    {
        var h = new Harness(this, ["fatal"]);
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg"]));
        await h.WaitFinished();
        Assert.Equal(new FailedRun(0, 0, 2, 0), h.Controller.TakeFailedRun());
    }

    [Fact]
    public async Task TakeFailedRun_RowRejectedAtEnqueue_IsARowFailure_EvenIfTheBatchFails()
    {
        // a.png ha lo stesso file d'uscita di a.jpg: riga scartata che punta al lotto, ma non ne fa parte.
        var h = new Harness(this, ["fatal"]);
        h.Controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg", "a.png"]));
        await h.WaitFinished();
        var rejected = h.Queue.Jobs.Single(j => j.InputPath == "a.png");
        Assert.NotNull(rejected.Batch.ErrorMessage);
        Assert.Equal(new FailedRun(0, 1, 2, 0), h.Controller.TakeFailedRun());
    }

    [Fact]
    public async Task TakeFinishedRun_OnlyWhenIdle_EachRowOnce()
    {
        var (controller, queue, runners) = Manual();
        controller.Enqueue(new LaunchRequest("veloce", ["a.jpg", "b.jpg"]));
        queue.Jobs.Single(j => j.InputPath == "a.jpg").Status = JobStatus.Done;
        queue.Jobs.Single(j => j.InputPath == "b.jpg").Status = JobStatus.Cancelled;

        // Col motore ancora vivo non c'e' nessuna tornata finita, e nulla viene segnato.
        Assert.Null(controller.TakeFinishedRun());

        runners[0].Exit.SetResult(new EngineExit(0, true, "log"));
        await WaitUntil(() => !controller.IsBusy, "il controller e' ancora occupato");
        Assert.Equal(new FinishedRun(1, 1), controller.TakeFinishedRun());
        // Gia' annunciata: chi chiede di nuovo (Finished e chiusura della domanda) non la riconta.
        Assert.Equal(new FinishedRun(0, 0), controller.TakeFinishedRun());

        // La tornata successiva parla solo delle righe nuove.
        controller.Enqueue(new LaunchRequest("veloce", ["c.jpg"]));
        queue.Jobs.Single(j => j.InputPath == "c.jpg").Status = JobStatus.Done;
        runners[1].Exit.SetResult(new EngineExit(0, true, "log"));
        await WaitUntil(() => !controller.IsBusy, "il controller e' ancora occupato");
        Assert.Equal(new FinishedRun(1, 0), controller.TakeFinishedRun());
    }

    [Fact]
    public async Task TakeFinishedRun_WithAnError_IsNull()
    {
        var (controller, queue, runners) = Manual();
        controller.Enqueue(new LaunchRequest("veloce", ["a.jpg", "b.jpg"]));
        queue.Jobs.Single(j => j.InputPath == "a.jpg").Status = JobStatus.Done;
        queue.Jobs.Single(j => j.InputPath == "b.jpg").Status = JobStatus.Error;
        runners[0].Exit.SetResult(new EngineExit(0, true, "log"));
        await WaitUntil(() => !controller.IsBusy, "il controller e' ancora occupato");

        // Con un errore la finestra resta aperta: nessun "Fatto".
        Assert.Null(controller.TakeFinishedRun());
    }

    [Fact]
    public async Task TakeFinishedRun_EnqueuedDuringShutdown_IsNotFinished()
    {
        var (controller, queue, runners) = Manual();
        controller.Enqueue(new LaunchRequest("veloce", ["a.jpg"]));
        var shutdown = controller.ShutdownAsync();
        controller.Enqueue(new LaunchRequest("veloce", ["b.jpg"]));
        runners[0].Exit.SetResult(new EngineExit(1, true, "log"));
        await shutdown;
        await WaitUntil(() => !controller.IsBusy, "il controller e' ancora occupato");

        // Nessun motore vivo, ma b aspetta la ripresa: la coda non e' finita.
        Assert.Null(controller.TakeFinishedRun());
    }

    [Fact]
    public async Task Finished_PostedBeforeNewEnqueue_IsNotRaisedWhileNewBatchRuns()
    {
        var ui = new QueuedContext();
        var runners = new List<ControllableRunner>();
        var queue = new BatchQueue();
        var controller = new QueueController(queue, (_, _, _) =>
        {
            var r = new ControllableRunner();
            runners.Add(r);
            return r;
        }, ui);
        var finished = 0;
        controller.Finished += (_, _) => finished++;

        controller.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        ui.Pump();
        runners[0].Exit.SetResult(new EngineExit(0, true, "log"));
        await ui.WaitForWork();
        ui.Pump();          // OnExit: coda vuota, Finished e' stato messo in coda ma non ancora consegnato
        Assert.True(ui.HasWork);
        Assert.Equal(0, finished);

        // Un secondo lancio arriva fra lo svuotamento e la consegna: parte subito un nuovo lotto.
        controller.Enqueue(new LaunchRequest("normale", ["b.jpg"]));
        Assert.True(controller.IsBusy);
        ui.Pump();
        Assert.Equal(0, finished);

        // Finito anche il nuovo lotto, Finished arriva una volta sola.
        runners[1].Exit.SetResult(new EngineExit(0, true, "log"));
        await ui.WaitForWork();
        ui.Pump();
        ui.Pump();
        Assert.Equal(1, finished);
        Assert.False(controller.IsBusy);
    }
}
