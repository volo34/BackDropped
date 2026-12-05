using System.Collections.Concurrent;

namespace BackDropped.Core.Tests;

public sealed class ModelManagerTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly string _logDir = Path.Combine(Path.GetTempPath(), "rb-mm-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _argv = new();
    private string _scenario = "ok";

    public void Dispose()
    {
        try { Directory.Delete(_logDir, true); } catch (IOException) { }
    }

    private const string CatalogPath = @"C:\cataloghi\catalogo.json";

    private (ModelManager Manager, QueueController Controller) Create(string batchScenario = "ok")
    {
        var controller = new QueueController(new BatchQueue(),
            (batch, files, onEvent) => EngineRunner.Start(TestEngine.Settings(batchScenario, _logDir), batch.Preset, files, onEvent), null);
        var manager = new ModelManager(controller,
            () => (TestEngine.Settings(_scenario, _logDir), new CatalogSelection(TestCatalog.Default, CatalogPath, false)),
            (settings, args, onEvent) =>
            {
                _argv.Enqueue(string.Join(" ", args));
                return EngineRunner.StartCommand(settings, args, onEvent);
            });
        return (manager, controller);
    }

    [Fact]
    public async Task Refresh_ReadsTheStateOfEveryModel_PassingTheCatalog()
    {
        var (m, _) = Create();
        Assert.Equal(ModelStatus.Unknown, m.StateOf("ben2").Status);
        await m.RefreshAsync().WaitAsync(Timeout);
        Assert.True(m.StatusKnown);
        Assert.Equal(ModelStatus.Installed, m.StateOf("birefnet_hr_matting").Status);
        Assert.Equal(445_000_000, m.StateOf("birefnet_hr_matting").SizeBytes);
        Assert.Equal(ModelStatus.NotInstalled, m.StateOf("birefnet_lite").Status);
        Assert.Equal(ModelStatus.NotInstalled, m.StateOf("ben2").Status);
        Assert.Equal(["modelli --catalogo " + CatalogPath], _argv);
    }

    [Fact]
    public async Task Refresh_ModelInTheCatalogButNotReported_IsUnsupported()
    {
        // Il motore ignora le voci con un caricatore che non conosce: non le riporta.
        var (m, _) = Create();
        var catalog = Catalog.Parse(TestCatalog.Json(extraModels: """
            , { "chiave": "futuro", "nome": "Futuro", "caricatore": "famiglia_nuova", "repo": "Org/F",
                "revisione": "5555555555555555555555555555555555555555", "nel_selettore": true }
            """));
        var m2 = new ModelManager(new QueueController(new BatchQueue(), (_, _, _) => throw new InvalidOperationException(), null),
            () => (TestEngine.Settings("ok", _logDir), new CatalogSelection(catalog, CatalogPath, true)),
            EngineRunner.StartCommand);
        await m2.RefreshAsync().WaitAsync(Timeout);
        Assert.Equal(ModelStatus.Unsupported, m2.StateOf("futuro").Status);
        Assert.Equal(ModelStatus.Installed, m2.StateOf("birefnet_matting").Status);
    }

    [Fact]
    public async Task Refresh_OldEngineWithoutTheCommand_StateStaysUnknown()
    {
        _scenario = "old";
        var (m, _) = Create();
        var changed = 0;
        m.Changed += (_, _) => Interlocked.Increment(ref changed);
        await m.RefreshAsync().WaitAsync(Timeout);
        Assert.False(m.StatusKnown);
        Assert.Equal(ModelStatus.Unknown, m.StateOf("birefnet_lite").Status);
        Assert.NotNull(m.ListError);
        Assert.True(changed > 0);
    }

    [Fact]
    public async Task Download_ShowsProgress_ThenInstalled()
    {
        var (m, _) = Create();
        await m.RefreshAsync().WaitAsync(Timeout);
        var progress = new ConcurrentQueue<ModelState>();
        m.Changed += (_, _) => progress.Enqueue(m.StateOf("birefnet_lite"));
        var done = m.Download("birefnet_lite");
        Assert.Equal(ModelStatus.Queued, m.StateOf("birefnet_lite").Status);
        await done.WaitAsync(Timeout);
        Assert.Equal(ModelStatus.Installed, m.StateOf("birefnet_lite").Status);
        Assert.Equal(4_000_000, m.StateOf("birefnet_lite").SizeBytes);
        Assert.Contains(progress, s => s is { Status: ModelStatus.Downloading, DoneBytes: 2_000_000, TotalBytes: 4_000_000 });
        Assert.Contains("scarica birefnet_lite --catalogo " + CatalogPath, _argv);
        Assert.Null(m.ErrorOf("birefnet_lite"));
    }

    [Fact]
    public async Task Download_Done_WrittenInTheRegistry_Remove_TakesItOut()
    {
        // Il registro delle revisioni scaricate serve alla disinstallazione (cataloghi precedenti).
        Directory.CreateDirectory(_logDir);
        var registry = Path.Combine(_logDir, "dati", DownloadedModels.FileName);
        var controller = new QueueController(new BatchQueue(), (_, _, _) => throw new InvalidOperationException(), null);
        var m = new ModelManager(controller,
            () => (TestEngine.Settings(_scenario, _logDir), new CatalogSelection(TestCatalog.Default, CatalogPath, false)),
            EngineRunner.StartCommand, registry);
        var lite = TestCatalog.Default.Models.Single(x => x.Key == "birefnet_lite");

        await m.Download("birefnet_lite").WaitAsync(Timeout);
        Assert.Equal([(lite.Repo, lite.Revision)], DownloadedModels.Load(registry));
        await m.Download("ben2").WaitAsync(Timeout);
        Assert.Equal(2, DownloadedModels.Load(registry).Count);

        Assert.Null(await m.RemoveAsync("birefnet_lite").WaitAsync(Timeout));
        Assert.DoesNotContain((lite.Repo, lite.Revision), DownloadedModels.Load(registry));
        Assert.Single(DownloadedModels.Load(registry));
    }

    [Fact]
    public async Task Download_RevisionAlreadyInTheCache_NotInTheRegistry()
    {
        // Revisione gia' completa (di un altro programma che condivide HF_HOME): il motore risponde
        // already_present=true e la disinstallazione non deve toglierla.
        _scenario = "present";
        Directory.CreateDirectory(_logDir);
        var registry = Path.Combine(_logDir, DownloadedModels.FileName);
        var controller = new QueueController(new BatchQueue(), (_, _, _) => throw new InvalidOperationException(), null);
        var m = new ModelManager(controller,
            () => (TestEngine.Settings(_scenario, _logDir), new CatalogSelection(TestCatalog.Default, CatalogPath, false)),
            EngineRunner.StartCommand, registry);
        await m.Download("ben2").WaitAsync(Timeout);
        Assert.Equal(ModelStatus.Installed, m.StateOf("ben2").Status);
        Assert.Empty(DownloadedModels.Load(registry));
    }

    [Fact]
    public async Task Download_Failed_NotInTheRegistry()
    {
        _scenario = "fatal";
        Directory.CreateDirectory(_logDir);
        var registry = Path.Combine(_logDir, DownloadedModels.FileName);
        var controller = new QueueController(new BatchQueue(), (_, _, _) => throw new InvalidOperationException(), null);
        var m = new ModelManager(controller,
            () => (TestEngine.Settings(_scenario, _logDir), new CatalogSelection(TestCatalog.Default, CatalogPath, false)),
            EngineRunner.StartCommand, registry);
        await m.Download("ben2").WaitAsync(Timeout);
        Assert.Empty(DownloadedModels.Load(registry));
    }

    [Fact]
    public async Task Download_Twice_IsOneDownload()
    {
        var (m, _) = Create();
        var a = m.Download("ben2");
        var b = m.Download("ben2");
        await Task.WhenAll(a, b).WaitAsync(Timeout);
        Assert.Single(_argv, x => x.StartsWith("scarica ben2"));
    }

    [Fact]
    public async Task Cancel_DuringTheDownload_BackToNotInstalled_NoError()
    {
        _scenario = "slow";
        var (m, _) = Create();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        m.Changed += (_, _) => { if (m.StateOf("ben2").Status == ModelStatus.Downloading) started.TrySetResult(); };
        var done = m.Download("ben2");
        await started.Task.WaitAsync(Timeout);
        m.Cancel("ben2");
        Assert.Equal(ModelStatus.Cancelling, m.StateOf("ben2").Status);
        await done.WaitAsync(Timeout);
        Assert.Equal(ModelStatus.NotInstalled, m.StateOf("ben2").Status);
        Assert.Null(m.ErrorOf("ben2"));
    }

    [Fact]
    public async Task Cancel_WhileQueued_NeverStarts()
    {
        var (m, c) = Create("slow");
        c.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        var done = m.Download("ben2");
        Assert.Equal(ModelStatus.Queued, m.StateOf("ben2").Status);
        m.Cancel("ben2");
        await done.WaitAsync(Timeout);
        Assert.NotEqual(ModelStatus.Queued, m.StateOf("ben2").Status);
        Assert.Empty(_argv);
        c.CancelAll();
    }

    [Fact]
    public async Task Download_Fatal_KeepsTheEngineMessageForTheUser()
    {
        _scenario = "fatal";
        var (m, _) = Create();
        await m.Download("ben2").WaitAsync(Timeout);
        Assert.Equal(ModelStatus.NotInstalled, m.StateOf("ben2").Status);
        Assert.Equal("Impossibile scaricare: nessuna connessione a internet.", m.ErrorOf("ben2"));
    }

    [Fact]
    public async Task Download_Crash_IsAnUnexpectedStop()
    {
        _scenario = "crash";
        var (m, _) = Create();
        await m.Download("ben2").WaitAsync(Timeout);
        Assert.StartsWith("Il download si è interrotto in modo imprevisto.", m.ErrorOf("ben2"));
    }

    [Fact]
    public async Task Download_PythonMissing_IsAnError()
    {
        var controller = new QueueController(new BatchQueue(), (_, _, _) => throw new InvalidOperationException(), null);
        var m = new ModelManager(controller,
            () => (TestEngine.Settings("ok", _logDir, python: @"C:\non\esiste\python.exe"), new CatalogSelection(TestCatalog.Default, null, false)),
            EngineRunner.StartCommand);
        await m.Download("ben2").WaitAsync(Timeout);
        Assert.StartsWith("Python non trovato in", m.ErrorOf("ben2"));
        Assert.DoesNotContain("elaborazione", m.ErrorOf("ben2"));
    }

    [Fact]
    public async Task Remove_BackToNotInstalled()
    {
        var (m, _) = Create();
        await m.RefreshAsync().WaitAsync(Timeout);
        var error = await m.RemoveAsync("birefnet_matting").WaitAsync(Timeout);
        Assert.Null(error);
        Assert.Equal(ModelStatus.NotInstalled, m.StateOf("birefnet_matting").Status);
        Assert.Contains("rimuovi birefnet_matting --catalogo " + CatalogPath, _argv);
    }

    [Fact]
    public async Task Remove_Twice_IsOneRemoval()
    {
        var (m, _) = Create();
        await m.RefreshAsync().WaitAsync(Timeout);
        var a = m.RemoveAsync("birefnet_matting");
        var b = m.RemoveAsync("birefnet_matting");
        Assert.Null(await a.WaitAsync(Timeout));
        Assert.Null(await b.WaitAsync(Timeout));
        Assert.Single(_argv, x => x.StartsWith("rimuovi birefnet_matting"));
    }

    [Fact]
    public async Task Remove_InUseByTheTimeItStarts_IsNotDone()
    {
        // M8: la rimozione aspetta un lotto; se intanto il modello e' stato scelto per una qualita', non parte.
        var (m, c) = Create("slow");
        await m.RefreshAsync().WaitAsync(Timeout);
        c.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        var inUse = false;
        var remove = m.RemoveAsync("birefnet_matting", canStart: () => !inUse);
        inUse = true;
        var error = await remove.WaitAsync(Timeout);
        // Il messaggio vero, non «Impossibile avviare l'elaborazione».
        Assert.Equal(ModelManager.InUseAtStart, error);
        Assert.Equal(ModelStatus.Installed, m.StateOf("birefnet_matting").Status);
        Assert.DoesNotContain(_argv, x => x.StartsWith("rimuovi"));
    }

    [Fact]
    public async Task Refresh_IsCheckingFromTheFirstChange()
    {
        // M13: il primo Changed vede gia' «verifica in corso».
        var (m, _) = Create();
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        m.Changed += (_, _) => first.TrySetResult(m.IsChecking);
        var refresh = m.RefreshAsync();
        Assert.True(await first.Task.WaitAsync(Timeout));
        await refresh.WaitAsync(Timeout);
    }

    [Fact]
    public void Choices_LeaveOutAModelBeingRemoved()
    {
        var installed = new HashSet<string> { "birefnet_hr_matting", "birefnet_matting" };
        var choices = ModelRules.ChoicesFor(TestCatalog.Default, installed.Contains, statusKnown: true, current: "birefnet_hr_matting",
            removing: k => k == "birefnet_matting");
        Assert.Equal(["birefnet_hr_matting"], choices.Select(c => c.Key));
    }

    [Fact]
    public async Task NoCatalogFile_NoCatalogoArgument()
    {
        var controller = new QueueController(new BatchQueue(), (_, _, _) => throw new InvalidOperationException(), null);
        var m = new ModelManager(controller,
            () => (TestEngine.Settings("ok", _logDir), new CatalogSelection(TestCatalog.Default, null, false)),
            (s, args, onEvent) => { _argv.Enqueue(string.Join(" ", args)); return EngineRunner.StartCommand(s, args, onEvent); });
        await m.RefreshAsync().WaitAsync(Timeout);
        Assert.Equal(["modelli"], _argv);
    }

    // ---- regole d'uso ----

    private static EngineSettings Settings(Dictionary<string, string>? models = null) =>
        TestEngine.Settings("ok", "log") with { Models = models ?? [] };

    [Fact]
    public void UsedBy_CountsDefaultsAndChoices()
    {
        Assert.Equal(["Alta"], ModelRules.UsedBy(Settings(), "birefnet_hr_matting"));
        Assert.Equal(["Bassa"], ModelRules.UsedBy(Settings(), "birefnet_lite"));
        Assert.Empty(ModelRules.UsedBy(Settings(), "ben2"));
        var s = Settings(new() { ["veloce"] = "birefnet_matting" });
        Assert.Empty(ModelRules.UsedBy(s, "birefnet_lite"));
        Assert.Equal(["Bassa", "Media"], ModelRules.UsedBy(s, "birefnet_matting"));
    }

    [Fact]
    public void Choices_OnlyDownloaded_PlusTheCurrentOne()
    {
        var installed = new HashSet<string> { "birefnet_hr_matting" };
        var choices = ModelRules.ChoicesFor(TestCatalog.Default, installed.Contains, statusKnown: true, current: "birefnet_lite");
        Assert.Equal(["birefnet_hr_matting", "birefnet_lite"], choices.Select(c => c.Key));
        Assert.Equal(["birefnet_hr_matting"],
            ModelRules.ChoicesFor(TestCatalog.Default, installed.Contains, statusKnown: true, current: "birefnet_hr_matting").Select(c => c.Key));
    }

    [Fact]
    public void Choices_StatusUnknown_AllSelectorModels()
    {
        // Senza risposta dal motore (motore precedente alla Fase 2e) non si nasconde niente.
        Assert.Equal(["birefnet_hr_matting", "birefnet_matting", "birefnet_lite"],
            ModelRules.ChoicesFor(TestCatalog.Default, _ => false, statusKnown: false, current: "birefnet_lite").Select(c => c.Key));
    }
}
