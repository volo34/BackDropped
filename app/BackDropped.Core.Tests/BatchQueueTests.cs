using BackDropped.Core;

namespace BackDropped.Core.Tests;

public class BatchQueueTests
{
    private static LaunchRequest Req(string preset, params string[] files) => new(preset, files);

    [Fact]
    public void Enqueue_SameFileSamePresetWaiting_Skipped()
    {
        var q = new BatchQueue();
        q.Enqueue(Req("normale", @"C:\a\x.jpg"));
        var r = q.Enqueue(Req("normale", @"C:\A\X.JPG"));
        Assert.Null(r.Added);
        Assert.Empty(r.Superseded);
        Assert.Single(q.Jobs);
    }

    [Fact]
    public void Enqueue_SameOutputInTheSameRequest_SecondIsAnErrorRow()
    {
        // foto.jpg e foto.png scriverebbero entrambe foto_cutout.png.
        var q = new BatchQueue();
        var r = q.Enqueue(Req("normale", @"C:\a\foto.jpg", @"C:\a\foto.png", @"C:\a\altra.png"));
        Assert.Equal(2, r.Added!.Jobs.Count);
        Assert.Equal(3, q.Jobs.Count);
        var rejected = q.Jobs.Single(j => j.InputPath.EndsWith("foto.png"));
        Assert.Equal(JobStatus.Error, rejected.Status);
        Assert.Equal("Stesso file d'uscita di foto.jpg.", rejected.ErrorMessage);
        Assert.DoesNotContain(rejected, r.Added.Jobs);
        Assert.Equal([@"C:\a\foto.jpg", @"C:\a\altra.png"], q.Start(r.Added));
    }

    [Fact]
    public void Enqueue_SameOutputAsARunningJob_IsAnErrorRow_NoBatch()
    {
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\foto.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new FileStartEvent(0, @"C:\a\foto.jpg"));
        var r = q.Enqueue(Req("massima", @"C:\A\FOTO.webp"));
        Assert.Null(r.Added);
        Assert.Equal(JobStatus.Error, q.Jobs[1].Status);
        Assert.Equal("Stesso file d'uscita di foto.jpg.", q.Jobs[1].ErrorMessage);
        // Il numero del lotto della riga d'errore non si riusa.
        Assert.NotEqual(q.Jobs[1].Batch.Id, q.Enqueue(Req("normale", @"C:\a\nuova.jpg")).Added!.Id);
    }

    [Fact]
    public void Enqueue_SameOutputAsAFinishedJob_Queues()
    {
        // Solo il lavoro ancora vivo conta: una foto gia' pronta non blocca un'altra con lo stesso nome.
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\foto.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new FileDoneEvent(0, "o", 1));
        Assert.NotNull(q.Enqueue(Req("normale", @"C:\a\foto.png")).Added);
    }

    [Fact]
    public void Enqueue_SameOutputAsACancellingJob_Queues()
    {
        // foto.jpg saltata (Annullamento…): foto.png, stesso file d'uscita, deve poter partire.
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\foto.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new FileStartEvent(0, @"C:\a\foto.jpg"));
        b.Jobs[0].Status = JobStatus.Cancelling;
        var r = q.Enqueue(Req("normale", @"C:\a\foto.png"));
        Assert.NotNull(r.Added);
        Assert.Equal(JobStatus.Waiting, q.Jobs[1].Status);
    }

    [Fact]
    public void Enqueue_SameFileOtherPresetRunning_StillQueues()
    {
        // Stesso ingresso (non un altro file): vale come prima, il nuovo preset si accoda.
        var q = new BatchQueue();
        var b = q.Enqueue(Req("veloce", @"C:\a\x.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new FileStartEvent(0, @"C:\a\x.jpg"));
        var r = q.Enqueue(Req("massima", @"C:\a\x.jpg"));
        Assert.NotNull(r.Added);
        Assert.DoesNotContain(q.Jobs, j => j.Status == JobStatus.Error);
    }

    [Fact]
    public void Enqueue_SameFileOtherPresetWaiting_Supersedes()
    {
        var q = new BatchQueue();
        var first = q.Enqueue(Req("veloce", @"C:\a\x.jpg")).Added!;
        var r = q.Enqueue(Req("massima", @"C:\a\x.jpg"));
        Assert.Single(r.Superseded);
        Assert.Equal("veloce", r.Superseded[0].Preset);
        Assert.Single(q.Jobs);
        Assert.Equal("massima", q.Jobs[0].Preset);
        Assert.Empty(first.Jobs);
        Assert.Same(r.Added, q.NextQueued());
    }

    [Fact]
    public void Enqueue_SameFileOtherPresetDone_Queues()
    {
        var q = new BatchQueue();
        var b = q.Enqueue(Req("veloce", @"C:\a\x.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new FileDoneEvent(0, "o", 1));
        var r = q.Enqueue(Req("massima", @"C:\a\x.jpg"));
        Assert.NotNull(r.Added);
        Assert.Empty(r.Superseded);
        Assert.Equal(2, q.Jobs.Count);
    }

    [Fact]
    public void Enqueue_SameFileSamePresetCancelling_Queues()
    {
        // R13: un file che si sta annullando non e' piu' lavoro vivo; rilanciarlo deve rifarlo.
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\x.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new FileStartEvent(0, @"C:\a\x.jpg"));
        b.Jobs[0].Status = JobStatus.Cancelling;

        var r = q.Enqueue(Req("normale", @"C:\a\x.jpg"));

        Assert.NotNull(r.Added);
        Assert.Empty(r.Superseded);
        Assert.Equal(2, q.Jobs.Count);
        Assert.Equal(JobStatus.Waiting, r.Added!.Jobs[0].Status);
    }

    [Fact]
    public void Enqueue_SamePresetRunning_OtherPresetWaiting_LastRequestWins()
    {
        // A in lavorazione (normale), B in attesa (veloce), poi di nuovo normale: senza il
        // superamento di B il ritaglio finale sarebbe veloce, contro l'ultima scelta.
        var q = new BatchQueue();
        var a = q.Enqueue(Req("normale", @"C:\a\x.jpg")).Added!;
        q.Start(a);
        q.Apply(a, new FileStartEvent(0, @"C:\a\x.jpg"));
        var b = q.Enqueue(Req("veloce", @"C:\a\x.jpg")).Added!;

        var r = q.Enqueue(Req("normale", @"C:\a\x.jpg"));

        Assert.Null(r.Added);
        Assert.Empty(b.Jobs);
        Assert.Equal("veloce", Assert.Single(r.Superseded).Preset);
        Assert.Equal("normale", Assert.Single(q.Jobs).Preset);
        Assert.Null(q.NextQueued());
    }

    [Fact]
    public void Start_AssignsIndicesInOrder_AfterSupersede()
    {
        var q = new BatchQueue();
        q.Enqueue(Req("veloce", @"C:\a\1.jpg", @"C:\a\2.jpg", @"C:\a\3.jpg"));
        q.Enqueue(Req("massima", @"C:\a\2.jpg"));
        var b = q.NextQueued()!;
        var paths = q.Start(b);
        Assert.Equal([@"C:\a\1.jpg", @"C:\a\3.jpg"], paths);
        Assert.Equal([0, 1], b.Jobs.Select(j => j.Index));
        Assert.Equal(BatchState.Loading, b.State);
    }

    [Fact]
    public void Start_SkipsCancelledJobs()
    {
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\1.jpg", @"C:\a\2.jpg", @"C:\a\3.jpg")).Added!;
        b.Jobs[0].Status = JobStatus.Cancelled;
        var paths = q.Start(b);
        Assert.Equal([@"C:\a\2.jpg", @"C:\a\3.jpg"], paths);
        Assert.Equal(-1, b.Jobs[0].Index);
        Assert.Equal(0, b.Jobs[1].Index);
        Assert.Equal(1, b.Jobs[2].Index);
    }

    [Fact]
    public void NextQueued_SkipsBatchWithNoWaitingJobs()
    {
        var q = new BatchQueue();
        var b1 = q.Enqueue(Req("normale", @"C:\a\1.jpg")).Added!;
        var b2 = q.Enqueue(Req("veloce", @"C:\a\2.jpg")).Added!;
        b1.Jobs[0].Status = JobStatus.Cancelled;
        Assert.Same(b2, q.NextQueued());
        Assert.Equal(BatchState.Finished, b1.State);
    }

    [Fact]
    public void Apply_FullSequence()
    {
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\1.jpg")).Added!;
        q.Start(b);
        var job = b.Jobs[0];
        q.Apply(b, new StartEvent("normale", "m", "cpu", null));
        Assert.Equal("cpu", b.Device);
        q.Apply(b, new ModelLoadingEvent());
        Assert.Equal(BatchState.Loading, b.State);
        q.Apply(b, new ModelReadyEvent(1));
        q.Apply(b, new FileStartEvent(0, @"C:\a\1.jpg"));
        Assert.Equal(JobStatus.Running, job.Status);
        q.Apply(b, new ProgressEvent(0, "inference", 0.5, 3));
        Assert.Equal("inference", job.Stage);
        Assert.Equal(3, job.EtaSeconds);
        Assert.InRange(job.Progress, 0.1, 0.9);
        q.Apply(b, new FileDoneEvent(0, "o", 12));
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal(1, job.Progress);
        Assert.Equal(TimeSpan.FromSeconds(12), job.Elapsed);
        q.Apply(b, new DoneEvent(1, 0, 0, 12));
        Assert.Equal(BatchState.Finished, b.State);
    }

    [Fact]
    public void Apply_DoneWinsOverCancelling()
    {
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\1.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new FileStartEvent(0, "p"));
        b.Jobs[0].Status = JobStatus.Cancelling;
        q.Apply(b, new FileDoneEvent(0, "o", 5));
        Assert.Equal(JobStatus.Done, b.Jobs[0].Status);
    }

    [Fact]
    public void Apply_UnknownStage_KeepsProgress()
    {
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\1.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new ProgressEvent(0, "inference", 0.5, null));
        var before = b.Jobs[0].Progress;
        Assert.True(before > 0);
        q.Apply(b, new ProgressEvent(0, "boh", 0.2, 4));
        Assert.Equal(before, b.Jobs[0].Progress);
        Assert.Equal("boh", b.Jobs[0].Stage);
        Assert.Equal(4, b.Jobs[0].EtaSeconds);
        q.Apply(b, new ProgressEvent(0, "inference", 0.1, null));
        Assert.Equal(before, b.Jobs[0].Progress);
    }

    [Fact]
    public void Apply_IgnoresSupersededIndex()
    {
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\1.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new FileDoneEvent(7, "o", 1));
        q.Apply(b, new FileErrorEvent(-1, "x"));
        Assert.Equal(JobStatus.Waiting, b.Jobs[0].Status);
    }

    [Fact]
    public void Apply_IgnoresUnreadableLine()
    {
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\1.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new UnreadableLine("???"));
        Assert.Equal(BatchState.Loading, b.State);
        Assert.Equal(JobStatus.Waiting, b.Jobs[0].Status);
    }

    [Theory]
    [InlineData("Impossibile avviare l'elaborazione. Dettagli: accesso negato", "Impossibile avviare l'elaborazione.")]
    [InlineData("L'elaborazione si e' interrotta. Dettagli nel log.", "L'elaborazione si e' interrotta.")]
    [InlineData("Una sola frase senza punto", "Una sola frase senza punto")]
    public void ShortReason_IsTheFirstSentence(string message, string expected) =>
        Assert.Equal(expected, BatchQueue.ShortReason(message));

    [Fact]
    public void FailRemaining_MarksOpenJobs()
    {
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\1.jpg", @"C:\a\2.jpg", @"C:\a\3.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new FileDoneEvent(0, "o", 1));
        q.Apply(b, new FileStartEvent(1, "p"));
        q.FailRemaining(b, "motore chiuso");
        Assert.Equal(JobStatus.Done, b.Jobs[0].Status);
        Assert.Equal(JobStatus.Error, b.Jobs[1].Status);
        // Sulle righe la prima frase (regge da sola); il testo completo sul lotto.
        Assert.Equal("motore chiuso", b.Jobs[2].ErrorMessage);
        Assert.Equal(BatchState.Finished, b.State);
        Assert.Equal("motore chiuso", b.ErrorMessage);
        Assert.True(q.HasErrors);
    }

    [Fact]
    public void EstimateRemaining_NullThenAverage()
    {
        var q = new BatchQueue();
        var b = q.Enqueue(Req("normale", @"C:\a\1.jpg", @"C:\a\2.jpg", @"C:\a\3.jpg", @"C:\a\4.jpg", @"C:\a\5.jpg")).Added!;
        q.Start(b);
        Assert.Null(q.EstimateRemaining());
        q.Apply(b, new FileDoneEvent(0, "o", 10));
        q.Apply(b, new FileDoneEvent(1, "o", 20));
        Assert.Equal(TimeSpan.FromSeconds(45), q.EstimateRemaining());
    }

    // Orologio finto: la barra a tempo deve dipendere solo dai secondi simulati.
    private sealed class Clock
    {
        public DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
    }

    private static (BatchQueue Queue, Batch Batch, FileJob Job, Clock Clock) RunningVeloceCpu()
    {
        var clock = new Clock();
        var q = new BatchQueue(() => clock.Now);
        var b = q.Enqueue(Req("veloce", @"C:.jpg")).Added!;
        q.Start(b);
        q.Apply(b, new StartEvent("veloce", "m", "cpu", null));
        q.Apply(b, new FileStartEvent(0, @"C:.jpg"));
        return (q, b, b.Jobs[0], clock);
    }

    private static double At(string stage, double fraction) => StageProgress.Overall("cpu", "veloce", stage, fraction);

    [Fact]
    public void Tick_InsideInference_ProgressGrowsWithTime()
    {
        var (q, b, job, clock) = RunningVeloceCpu();
        q.Apply(b, new ProgressEvent(0, "inference", 0, null));
        var start = job.Progress;
        Assert.Equal(At("inference", 0), start, 1e-9);

        clock.Advance(5);
        Assert.True(q.Tick());
        Assert.Equal(At("inference", 5 / 16.63), job.Progress, 1e-9);
        Assert.True(job.Progress > start);

        clock.Advance(3);
        q.Tick();
        Assert.Equal(At("inference", 8 / 16.63), job.Progress, 1e-9);
    }

    [Fact]
    public void Tick_StopsAtNinetyPercentOfStage_UntilNextStageEvent()
    {
        var (q, b, job, clock) = RunningVeloceCpu();
        q.Apply(b, new ProgressEvent(0, "inference", 0, null));
        clock.Advance(1000);
        q.Tick();
        Assert.Equal(At("inference", 0.9), job.Progress, 1e-9);
        Assert.True(job.Progress < At("refine", 0));
    }

    [Fact]
    public void Tick_SameStageEvent_KeepsStageStartTime()
    {
        var (q, b, job, clock) = RunningVeloceCpu();
        q.Apply(b, new ProgressEvent(0, "inference", 0, null));
        clock.Advance(8);
        // Un altro evento dello stesso stadio non fa ripartire il cronometro dello stadio.
        q.Apply(b, new ProgressEvent(0, "inference", 0.1, null));
        clock.Advance(1);
        q.Tick();
        Assert.Equal(At("inference", 9 / 16.63), job.Progress, 1e-9);
    }

    [Fact]
    public void Tick_RealRefineFractionWinsWhenLarger()
    {
        var (q, b, job, clock) = RunningVeloceCpu();
        q.Apply(b, new ProgressEvent(0, "refine", 0.95, 1));
        Assert.Equal(At("refine", 0.95), job.Progress, 1e-9);
        clock.Advance(0.1);
        q.Tick();
        Assert.Equal(At("refine", 0.95), job.Progress, 1e-9);
    }

    [Fact]
    public void Progress_NeverDecreases_WhenNextEventArrives()
    {
        var (q, b, job, clock) = RunningVeloceCpu();
        q.Apply(b, new ProgressEvent(0, "inference", 0, null));
        clock.Advance(1000);
        q.Tick();
        var capped = job.Progress;

        q.Apply(b, new ProgressEvent(0, "inference", 0, null));
        Assert.Equal(capped, job.Progress, 1e-12);

        q.Apply(b, new ProgressEvent(0, "refine", 0, null));
        Assert.Equal(At("refine", 0), job.Progress, 1e-9);
        Assert.True(job.Progress >= capped);
    }

    [Fact]
    public void Tick_UnknownStage_KeepsPreviousValue()
    {
        var (q, b, job, clock) = RunningVeloceCpu();
        q.Apply(b, new ProgressEvent(0, "inference", 0, null));
        clock.Advance(4);
        q.Tick();
        var before = job.Progress;

        q.Apply(b, new ProgressEvent(0, "boh", 0.5, null));
        clock.Advance(30);
        q.Tick();
        Assert.Equal(before, job.Progress, 1e-12);
    }

    [Fact]
    public void Tick_OnlyRunningJobsMove_ReturnsFalseWhenNoneRunning()
    {
        var (q, b, job, clock) = RunningVeloceCpu();
        q.Apply(b, new ProgressEvent(0, "inference", 0, null));
        job.Status = JobStatus.Cancelling;
        var before = job.Progress;
        clock.Advance(5);
        Assert.False(q.Tick());
        Assert.Equal(before, job.Progress, 1e-12);
    }

    [Fact]
    public void Enqueue_ManyFilesOtherPreset_SupersededAllAtOnce_OrderKept()
    {
        var q = new BatchQueue();
        var files = Enumerable.Range(0, 500).Select(i => $@"C:\a\{i}.jpg").ToArray();
        var first = q.Enqueue(Req("veloce", [@"C:\a\resta.jpg", .. files])).Added!;
        var r = q.Enqueue(Req("massima", files));
        Assert.Equal(files, r.Superseded.Select(j => j.InputPath));
        Assert.Equal([@"C:\a\resta.jpg"], first.Jobs.Select(j => j.InputPath));
        Assert.Equal([@"C:\a\resta.jpg", .. files], q.Jobs.Select(j => j.InputPath));
        Assert.Equal(["veloce", .. Enumerable.Repeat("massima", 500)], q.Jobs.Select(j => j.Preset));
        Assert.Same(first, q.NextQueued());
    }

    [Fact]
    public void Apply_JobSupersededInTheRunningBatch_EventIgnored()
    {
        // Il lotto e' partito, il secondo file e' ancora in attesa: superato, i suoi eventi non lo toccano piu'.
        var q = new BatchQueue();
        var b = q.Enqueue(Req("veloce", @"C:\a\1.jpg", @"C:\a\2.jpg")).Added!;
        q.Start(b);
        var old = b.Jobs[1];
        Assert.Single(q.Enqueue(Req("massima", @"C:\a\2.jpg")).Superseded);
        q.Apply(b, new FileDoneEvent(1, "o", 1));
        Assert.Equal(JobStatus.Waiting, old.Status);
        q.Apply(b, new FileDoneEvent(0, "o", 1));
        Assert.Equal(JobStatus.Done, b.Jobs[0].Status);
    }

    [Theory]
    [InlineData("foto.png", "foto")]
    [InlineData(".png", ".png")]
    [InlineData("..png", ".")]
    [InlineData("a.", "a.")]
    [InlineData(".a.b", ".a")]
    [InlineData("a.b.c", "a.b")]
    [InlineData("a", "a")]
    [InlineData("..", "..")]
    [InlineData("...", "...")]
    [InlineData("a..", "a..")]
    [InlineData(".a.", ".a.")]
    [InlineData(".a..b", ".a.")]
    [InlineData("a .png", "a ")]
    public void PythonStem_LikePathlib(string name, string stem) =>
        // Valori attesi presi da pathlib.PurePath(name).stem (Python 3.12 del venv di sviluppo; 3.13 uguale).
        Assert.Equal(stem, FileJob.PythonStem(name));

    [Fact]
    public void OutputPath_NameStartingWithADot_LikeTheEngine()
    {
        var b = new Batch(1, "normale");
        Assert.Equal(@"C:\a\.png_cutout.png", new FileJob(@"C:\a\.png", "normale", b).OutputPath);
        Assert.Equal(@"C:\a\._cutout.png", new FileJob(@"C:\a\..png", "normale", b).OutputPath);
        Assert.Equal(@"C:\a\foto_cutout.png", new FileJob(@"C:\a\foto.jpg", "normale", b).OutputPath);
    }

    [Fact]
    public void Enqueue_DotFiles_DifferentOutputs_BothQueued()
    {
        // .png -> .png_cutout.png, .jpg -> .jpg_cutout.png: per il motore sono due uscite diverse.
        var q = new BatchQueue();
        var r = q.Enqueue(Req("normale", @"C:\a\.png", @"C:\a\.jpg"));
        Assert.Equal(2, r.Added!.Jobs.Count);
    }
}
