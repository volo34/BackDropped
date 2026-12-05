using System.Collections.Concurrent;

namespace BackDropped.Core.Tests;

/// <summary>
/// I comandi di gestione dei modelli passano dalla stessa coda dei lotti (Fase 2e): mai due motori
/// vivi. Regola: un comando parte solo a coda ferma (nessun lotto in corso o in attesa) e, mentre
/// gira, i lotti nuovi aspettano lui. I comandi vanno uno alla volta, nell'ordine.
/// </summary>
public sealed class EngineTaskTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly string _logDir = Path.Combine(Path.GetTempPath(), "rb-task-" + Guid.NewGuid().ToString("N"));
    private int _alive, _max;
    private readonly ConcurrentQueue<string> _order = new();

    public void Dispose()
    {
        try { Directory.Delete(_logDir, true); } catch (IOException) { }
    }

    private sealed class Counted(IEngineRunner inner, Func<Task<EngineExit>, Task<EngineExit>> wrap) : IEngineRunner
    {
        public void Skip(int index) => inner.Skip(index);
        public void CancelAll() => inner.CancelAll();
        public Task<EngineExit> Completion { get; } = wrap(inner.Completion);
    }

    private IEngineRunner Track(string name, Func<IEngineRunner> start)
    {
        var alive = Interlocked.Increment(ref _alive);
        int seen;
        while (alive > (seen = Volatile.Read(ref _max)))
            if (Interlocked.CompareExchange(ref _max, alive, seen) == seen) break;
        _order.Enqueue("start " + name);
        try
        {
            return new Counted(start(), async c =>
            {
                try { return await c; }
                finally
                {
                    _order.Enqueue("end " + name);
                    Interlocked.Decrement(ref _alive);
                }
            });
        }
        catch
        {
            Interlocked.Decrement(ref _alive);
            throw;
        }
    }

    private QueueController Controller(string batchScenario = "slow") => new(new BatchQueue(),
        (batch, files, onEvent) => Track("lotto", () => EngineRunner.Start(TestEngine.Settings(batchScenario, _logDir), batch.Preset, files, onEvent)),
        null);

    private Func<Action<EngineEvent>, IEngineRunner> Command(string scenario, params string[] args) => onEvent =>
        Track(string.Join(" ", args), () => EngineRunner.StartCommand(TestEngine.Settings(scenario, _logDir), args, onEvent));

    [Fact]
    public async Task Task_Alone_RunsAndDeliversItsEvents()
    {
        var c = Controller();
        var events = new ConcurrentQueue<EngineEvent>();
        var t = c.RunEngineTask("modelli", Command("ok", "modelli"), events.Enqueue);
        var r = await t.Completion.WaitAsync(Timeout);
        Assert.False(r.Cancelled);
        Assert.Null(r.Error);
        Assert.Equal(0, r.Exit!.ExitCode);
        Assert.Equal(4, events.OfType<ModelStatusEvent>().Count());
        Assert.Single(events.OfType<CommandDoneEvent>());
        Assert.False(c.HasEngineTask);
        Assert.StartsWith("modelli-", Path.GetFileName(r.Exit.LogPath));
    }

    [Fact]
    public async Task Task_RequestedDuringABatch_StartsAfterIt()
    {
        var c = Controller("slow");
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        c.Finished += (_, _) => finished.TrySetResult();
        c.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        Assert.True(c.IsBusy);
        var t = c.RunEngineTask("scarica", Command("ok", "scarica", "ben2"), _ => { });
        Assert.True(c.HasEngineTask);
        await t.Completion.WaitAsync(Timeout);
        Assert.Equal(1, Volatile.Read(ref _max));
        Assert.Equal(["start lotto", "end lotto", "start scarica ben2", "end scarica ben2"], _order);
    }

    [Fact]
    public async Task Batch_EnqueuedDuringADownload_WaitsForIt_WithAStatusLine()
    {
        var c = Controller("ok");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = c.RunEngineTask("scarica", Command("slow", "scarica", "ben2"),
            ev => { if (ev is DownloadProgressEvent) started.TrySetResult(); }, isDownload: true);
        await started.Task.WaitAsync(Timeout);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        c.Finished += (_, _) => finished.TrySetResult();
        c.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        Assert.False(c.IsBusy);
        Assert.Equal(QueueController.WaitingForTaskStatus, c.StatusLine);
        await t.Completion.WaitAsync(Timeout);
        await finished.Task.WaitAsync(Timeout);
        Assert.Equal(1, Volatile.Read(ref _max));
        Assert.Equal(["start scarica ben2", "end scarica ben2", "start lotto", "end lotto"], _order);
        Assert.Null(c.StatusLine);
    }

    [Fact]
    public async Task OnlyDownloads_CountAsDownloads_AndTheStatusLineSaysWhichOperation()
    {
        // M5: «modelli» (a ogni apertura delle Impostazioni) non e' un download: non ferma la chiusura
        // automatica e la riga di stato non parla di download.
        var c = Controller("slow");
        c.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        var list = c.RunEngineTask("modelli", Command("ok", "modelli"), _ => { });
        Assert.True(c.HasEngineTask);
        Assert.False(c.HasDownloadTask);
        var download = c.RunEngineTask("scarica ben2", Command("ok", "scarica", "ben2"), _ => { }, isDownload: true);
        Assert.True(c.HasDownloadTask);
        c.CancelEngineTask(download);
        Assert.False(c.HasDownloadTask);
        c.CancelEngineTask(list);
        c.CancelAll();
        await Task.WhenAll(list.Completion, download.Completion).WaitAsync(Timeout);
    }

    [Fact]
    public async Task WaitingStatus_NamesTheModelsOperation_WhenItIsNotADownload()
    {
        var c = Controller("ok");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Un «scarica» lento ma non dichiarato download: la riga deve essere quella neutra.
        var t = c.RunEngineTask("rimuovi", Command("slow", "scarica", "ben2"),
            ev => { if (ev is DownloadProgressEvent) started.TrySetResult(); });
        await started.Task.WaitAsync(Timeout);
        c.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        Assert.Equal(QueueController.WaitingForModelsStatus, c.StatusLine);
        c.CancelEngineTask(t);
        await t.Completion.WaitAsync(Timeout);
        c.CancelAll();
    }

    [Fact]
    public async Task AlongsideTask_StartsAtOnce_DuringABatch_AndBatchesDoNotWaitForIt()
    {
        // I1: un comando accanto ai lotti (il download del supporto NVIDIA) parte subito e non ferma
        // ne' il lotto in corso ne' quelli nuovi; conta come download e la chiusura lo annulla.
        var c = Controller("slow");
        c.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        var t = c.RunEngineTask("scarica", Command("slow", "scarica", "ben2"), _ => { }, isDownload: true, alongsideBatches: true);
        Assert.Equal(["start lotto", "start scarica ben2"], _order);
        Assert.True(c.IsBusy);
        Assert.True(c.HasEngineTask);
        Assert.True(c.HasDownloadTask);
        c.Enqueue(new LaunchRequest("veloce", ["b.jpg"]));
        Assert.NotEqual(QueueController.WaitingForTaskStatus, c.StatusLine);
        await c.ShutdownAsync().WaitAsync(Timeout);
        var r = await t.Completion.WaitAsync(Timeout);
        Assert.True(r.Cancelled);
        Assert.False(c.HasEngineTask);
        // OnExit del lotto e' un passo dopo l'uscita del processo: ShutdownAsync puo' tornare un attimo prima.
        var deadline = DateTime.UtcNow + Timeout;
        while (c.IsBusy && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.False(c.IsBusy);
    }

    [Fact]
    public async Task BetweenBatchesTask_RunsAfterTheRunningBatch_BeforeTheQueuedOnes()
    {
        // N2: lo scambio del supporto NVIDIA passa avanti ai lotti ancora in coda (il motore e' fermo tra uno e
        // l'altro), cosi' un flusso continuo di foto non lo rimanda all'infinito; mai con un motore vivo.
        var c = Controller("slow");
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        c.Finished += (_, _) => finished.TrySetResult();
        c.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        c.Enqueue(new LaunchRequest("veloce", ["b.jpg"]));
        var swap = c.RunEngineTask("scambio", Command("ok", "scarica", "ben2"), _ => { }, isDownload: true, betweenBatches: true);
        Assert.True(c.HasDownloadTask);
        await swap.Completion.WaitAsync(Timeout);
        await finished.Task.WaitAsync(Timeout);
        Assert.Equal(["start lotto", "end lotto", "start scarica ben2", "end scarica ben2", "start lotto", "end lotto"], _order);
        Assert.Equal(1, Volatile.Read(ref _max));
    }

    [Fact]
    public async Task Tasks_RunOneAtATime_InOrder()
    {
        var c = Controller();
        var a = c.RunEngineTask("a", Command("ok", "scarica", "ben2"), _ => { });
        var b = c.RunEngineTask("b", Command("ok", "scarica", "birefnet_lite"), _ => { });
        await Task.WhenAll(a.Completion, b.Completion).WaitAsync(Timeout);
        Assert.Equal(1, Volatile.Read(ref _max));
        Assert.Equal(["start scarica ben2", "end scarica ben2", "start scarica birefnet_lite", "end scarica birefnet_lite"], _order);
    }

    [Fact]
    public async Task CancelPending_NeverStarts()
    {
        var c = Controller("slow");
        c.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        var t = c.RunEngineTask("scarica", Command("ok", "scarica", "ben2"), _ => { });
        c.CancelEngineTask(t);
        var r = await t.Completion.WaitAsync(Timeout);
        Assert.True(r.Cancelled);
        Assert.Null(r.Exit);
        Assert.False(c.HasEngineTask);
        c.CancelAll();
        await Task.Delay(200);
        Assert.DoesNotContain("start scarica ben2", _order);
    }

    [Fact]
    public async Task CancelRunning_SendsCancel_AndTheEngineConfirms()
    {
        var c = Controller();
        var events = new ConcurrentQueue<EngineEvent>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // "hold": dopo il primo passo il download aspetta il cancel, cosi' l'esito non dipende da quanto
        // il runner tarda a consegnare l'evento al test (su una macchina carica puo' arrivare a download finito).
        var t = c.RunEngineTask("scarica", Command("hold", "scarica", "ben2"), ev =>
        {
            events.Enqueue(ev);
            if (ev is DownloadProgressEvent) started.TrySetResult();
        });
        await started.Task.WaitAsync(Timeout);
        c.CancelEngineTask(t);
        var r = await t.Completion.WaitAsync(Timeout);
        Assert.True(r.Cancelled);
        Assert.Equal(1, r.Exit!.ExitCode);
        Assert.Single(events.OfType<DownloadCancelledEvent>());
        Assert.Empty(events.OfType<DownloadDoneEvent>());
    }

    [Fact]
    public async Task UnexpectedFailure_ShowsAShortMessage_AndTheDetailsGoToTheLog()
    {
        var c = Controller();
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        c.Log = log.Enqueue;
        var bad = c.RunEngineTask("bad", _ => throw new InvalidOperationException("segreto tecnico"), _ => { });
        var r = await bad.Completion.WaitAsync(Timeout);
        Assert.Equal("Impossibile avviare l'elaborazione. Dettagli nel log.", r.Error);
        Assert.DoesNotContain("segreto", r.Error);
        Assert.Contains(log, l => l.Contains("segreto tecnico") && l.Contains("bad"));
    }

    [Fact]
    public async Task StartFailure_IsAnError_AndTheNextTaskRuns()
    {
        var c = Controller();
        var bad = c.RunEngineTask("bad", _ => throw new FileNotFoundException("Python non trovato"), _ => { });
        var good = c.RunEngineTask("good", Command("ok", "modelli"), _ => { });
        var r = await bad.Completion.WaitAsync(Timeout);
        Assert.Contains("Python non trovato", r.Error);
        Assert.Equal(0, (await good.Completion.WaitAsync(Timeout)).Exit!.ExitCode);
    }

    [Fact]
    public async Task Shutdown_CancelsTheRunningAndThePendingTasks_AndWaits()
    {
        var c = Controller();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = c.RunEngineTask("a", Command("slow", "scarica", "ben2"), ev => { if (ev is DownloadProgressEvent) started.TrySetResult(); });
        var b = c.RunEngineTask("b", Command("ok", "scarica", "birefnet_lite"), _ => { });
        await started.Task.WaitAsync(Timeout);
        await c.ShutdownAsync().WaitAsync(Timeout);
        Assert.Equal(0, Volatile.Read(ref _alive));
        Assert.True((await a.Completion.WaitAsync(Timeout)).Cancelled);
        Assert.True((await b.Completion.WaitAsync(Timeout)).Cancelled);
        Assert.DoesNotContain("start scarica birefnet_lite", _order);
        // Dopo la chiusura nessun comando nuovo parte.
        var late = c.RunEngineTask("late", Command("ok", "modelli"), _ => { });
        Assert.True((await late.Completion.WaitAsync(Timeout)).Cancelled);
    }

    [Fact]
    public async Task OldEngine_WithoutTheCommands_EndsWithAnExitCodeAndNoEvents()
    {
        var c = Controller();
        var events = new ConcurrentQueue<EngineEvent>();
        var r = await c.RunEngineTask("modelli", Command("old", "modelli"), events.Enqueue).Completion.WaitAsync(Timeout);
        Assert.Equal(2, r.Exit!.ExitCode);
        Assert.Empty(events);
    }
}
