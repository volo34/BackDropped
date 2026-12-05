using System.Collections.Concurrent;

namespace BackDropped.Core.Tests;

public sealed class EngineRunnerTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly string _logDir = Path.Combine(Path.GetTempPath(), "rb-test-" + Guid.NewGuid().ToString("N"));
    private static readonly string[] ThreeFiles = ["a.jpg", "b.jpg", "c.jpg"];

    public void Dispose()
    {
        try { Directory.Delete(_logDir, true); } catch (IOException) { }
    }

    private EngineSettings Settings(string scenario, string? python = null) => TestEngine.Settings(scenario, _logDir, python);

    // Nessuno sleep come sincronizzazione: si aspetta la fine con un tetto di 30 s e si
    // fallisce con un messaggio chiaro invece di restare appesi.
    private static async Task<EngineExit> Finish(IEngineRunner runner)
    {
        var finished = await Task.WhenAny(runner.Completion, Task.Delay(Timeout));
        Assert.True(finished == runner.Completion, "il motore finto non e' terminato entro 30 s");
        return await runner.Completion;
    }

    [Fact]
    public async Task Ok_DeliversAllEventsThenExit0()
    {
        var events = new ConcurrentQueue<EngineEvent>();
        var runner = EngineRunner.Start(Settings("ok"), "normale", ThreeFiles, events.Enqueue);
        var exit = await Finish(runner);

        Assert.Equal(0, exit.ExitCode);
        Assert.True(exit.SawDone);
        var list = events.ToList();
        Assert.IsType<StartEvent>(list[0]);
        Assert.IsType<DoneEvent>(list[^1]);
        Assert.Equal(3, list.OfType<FileDoneEvent>().Count());
    }

    [Fact]
    public async Task Garbage_DeliversUnreadableAndContinues()
    {
        var events = new ConcurrentQueue<EngineEvent>();
        var runner = EngineRunner.Start(Settings("garbage"), "normale", ThreeFiles, events.Enqueue);
        var exit = await Finish(runner);

        Assert.True(exit.SawDone);
        var unreadable = Assert.Single(events.OfType<UnreadableLine>());
        Assert.Equal("{\"event\":\"progr", unreadable.Raw);
        Assert.Equal(3, events.OfType<FileDoneEvent>().Count());
    }

    [Fact]
    public async Task Fatal_Exit2()
    {
        var events = new ConcurrentQueue<EngineEvent>();
        var runner = EngineRunner.Start(Settings("fatal"), "normale", ThreeFiles, events.Enqueue);
        var exit = await Finish(runner);

        Assert.Equal(2, exit.ExitCode);
        Assert.False(exit.SawDone);
        Assert.Contains(events, e => e is FatalEvent);
    }

    [Fact]
    public async Task Crash_NoDone()
    {
        var events = new ConcurrentQueue<EngineEvent>();
        var runner = EngineRunner.Start(Settings("crash"), "normale", ThreeFiles, events.Enqueue);
        var exit = await Finish(runner);

        Assert.Equal(3, exit.ExitCode);
        Assert.False(exit.SawDone);
        Assert.Contains(events, e => e is FileStartEvent { Index: 0 });
    }

    [Fact]
    public async Task Skip_Slow_CancelsOnlyThatFile()
    {
        var events = new ConcurrentQueue<EngineEvent>();
        // Il callback gira sul thread di lettura e puo' scattare prima che Start restituisca
        // il runner: lo si attende qui invece di dormire.
        var runnerReady = new TaskCompletionSource<IEngineRunner>();
        void OnEvent(EngineEvent e)
        {
            events.Enqueue(e);
            if (e is FileStartEvent { Index: 0 })
            {
                runnerReady.Task.Wait(Timeout);
                runnerReady.Task.Result.Skip(1);
            }
        }

        var runner = EngineRunner.Start(Settings("slow"), "normale", ThreeFiles, OnEvent);
        runnerReady.SetResult(runner);
        var exit = await Finish(runner);

        Assert.Equal(1, exit.ExitCode);
        Assert.Equal([1], events.OfType<FileCancelledEvent>().Select(e => e.Index).ToArray());
        Assert.Equal([0, 2], events.OfType<FileDoneEvent>().Select(e => e.Index).OrderBy(i => i).ToArray());
    }

    [Fact]
    public async Task CancelAll_Slow()
    {
        var events = new ConcurrentQueue<EngineEvent>();
        var runnerReady = new TaskCompletionSource<IEngineRunner>();
        void OnEvent(EngineEvent e)
        {
            events.Enqueue(e);
            if (e is FileStartEvent { Index: 0 })
            {
                runnerReady.Task.Wait(Timeout);
                runnerReady.Task.Result.CancelAll();
            }
        }

        var runner = EngineRunner.Start(Settings("slow"), "normale", ThreeFiles, OnEvent);
        runnerReady.SetResult(runner);
        var exit = await Finish(runner);

        Assert.Equal(1, exit.ExitCode);
        Assert.True(exit.SawDone);
        Assert.Empty(events.OfType<FileDoneEvent>());
        Assert.Equal([0, 1, 2], events.OfType<FileCancelledEvent>().Select(e => e.Index).OrderBy(i => i).ToArray());
    }

    [Fact]
    public void Start_MissingPython_Throws()
    {
        var missing = Path.Combine(_logDir, "non-esiste", "python.exe");
        var ex = Assert.Throws<FileNotFoundException>(() =>
            EngineRunner.Start(Settings("ok", missing), "normale", ThreeFiles, _ => { }));
        Assert.Contains(missing, ex.Message);
    }

    [Fact]
    public async Task Log_ContainsStderr()
    {
        var runner = EngineRunner.Start(Settings("ok"), "normale", ThreeFiles, _ => { });
        var exit = await Finish(runner);

        Assert.StartsWith(_logDir, exit.LogPath);
        Assert.Contains("fake engine: avvio", File.ReadAllText(exit.LogPath));
    }

    [Fact]
    public async Task Start_UsesConfiguredWorkingDirectory()
    {
        // Spec §4.4: la cartella di lavoro viene dalle impostazioni, non da quella da cui e'
        // stata lanciata l'app (con python -m la cartella corrente finirebbe in sys.path).
        var work = Directory.CreateDirectory(Path.Combine(_logDir, "lavoro è")).FullName;
        var runner = EngineRunner.Start(TestEngine.Settings("ok", _logDir, workDir: work), "normale", ThreeFiles, _ => { });
        var exit = await Finish(runner);

        Assert.Contains($"fake engine: cartella di lavoro {work}", File.ReadAllText(exit.LogPath));
    }

    [Fact]
    public async Task Start_KeepsOnlyTheNewestLogs()
    {
        Directory.CreateDirectory(_logDir);
        // Lotti vecchi: il nome porta data e ora, quindi l'ordine dei nomi e' quello del tempo.
        for (var i = 0; i < EngineRunner.KeptLogs + 5; i++)
            File.WriteAllText(Path.Combine(_logDir, $"lotto-20200101-0000{i:00}-abcdef.log"), "vecchio");
        var other = Path.Combine(_logDir, "app.log");
        File.WriteAllText(other, "non e' un log di lotto");

        var exit = await Finish(EngineRunner.Start(Settings("ok"), "normale", ThreeFiles, _ => { }));

        var logs = Directory.GetFiles(_logDir, "lotto-*.log").Order(StringComparer.Ordinal).ToList();
        Assert.Equal(EngineRunner.KeptLogs, logs.Count);
        Assert.Equal(exit.LogPath, logs[^1]);
        // Restano i piu' recenti: i 6 piu' vecchi (00..05) sono andati.
        Assert.EndsWith("lotto-20200101-000006-abcdef.log", logs[0]);
        Assert.True(File.Exists(other));
    }

    [Fact]
    public async Task TwoBatchesGetDistinctLogs()
    {
        var a = EngineRunner.Start(Settings("ok"), "normale", ThreeFiles, _ => { });
        var b = EngineRunner.Start(Settings("ok"), "normale", ThreeFiles, _ => { });
        var ea = await Finish(a);
        var eb = await Finish(b);
        Assert.NotEqual(ea.LogPath, eb.LogPath);
    }
}

public sealed class EngineSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rb-set-" + Guid.NewGuid().ToString("N"));
    public EngineSettingsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void DevelopmentPython_VariableWins()
    {
        Assert.Equal(@"X:\py\python.exe", EngineSettings.FindDevelopmentPython(
            v => v == EngineSettings.DevPythonVariable ? @"X:\py\python.exe" : null, _dir));
    }

    [Fact]
    public void DevelopmentPython_RelativeVariable_MadeAbsolute()
    {
        var found = EngineSettings.FindDevelopmentPython(
            v => v == EngineSettings.DevPythonVariable ? @"py\python.exe" : null, _dir);
        Assert.True(Path.IsPathFullyQualified(found));
        Assert.Equal(Path.GetFullPath(@"py\python.exe"), found);
    }

    [Fact]
    public void DevelopmentPython_FoundInRepositoryRoot()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".git"));
        var python = Path.Combine(_dir, EngineSettings.DevPythonRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(python)!);
        File.WriteAllText(python, "");
        var deep = Path.Combine(_dir, "app", "BackDropped", "bin", "x64", "Release");
        Directory.CreateDirectory(deep);
        Assert.Equal(python, EngineSettings.FindDevelopmentPython(v => v == EngineSettings.DevPythonVariable ? "" : null, deep));
    }

    [Fact]
    public void DevelopmentPython_NoRepositoryRoot_VenvHigherUpNotUsed()
    {
        // Nessuna cartella con .git risalendo: un venv trovato piu' in alto (o a meta' strada) non si usa.
        var above = Path.Combine(_dir, EngineSettings.DevPythonRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(above)!);
        File.WriteAllText(above, "");
        var start = Path.Combine(_dir, "a", "bin");
        var between = Path.Combine(_dir, "a", EngineSettings.DevPythonRelativePath);
        Directory.CreateDirectory(start);
        Directory.CreateDirectory(Path.GetDirectoryName(between)!);
        File.WriteAllText(between, "");
        Assert.Equal(Path.Combine(start, EngineSettings.DevPythonRelativePath),
            EngineSettings.FindDevelopmentPython(_ => null, start));
    }

    [Fact]
    public void DevelopmentPython_VenvBelowTheRoot_NotUsed()
    {
        // Solo la radice del repository conta: un venv in una sottocartella attraversata no.
        Directory.CreateDirectory(Path.Combine(_dir, ".git"));
        var start = Path.Combine(_dir, "app", "bin");
        var below = Path.Combine(_dir, "app", EngineSettings.DevPythonRelativePath);
        Directory.CreateDirectory(start);
        Directory.CreateDirectory(Path.GetDirectoryName(below)!);
        File.WriteAllText(below, "");
        Assert.Equal(Path.Combine(start, EngineSettings.DevPythonRelativePath),
            EngineSettings.FindDevelopmentPython(_ => null, start));
    }

    [Fact]
    public void DevelopmentPython_NotFound_AbsolutePathUnderStart()
    {
        // Senza venv: un percorso assoluto sotto la cartella di partenza (non esiste: «Python non trovato»),
        // mai relativo, che si risolverebbe contro la cartella corrente.
        var start = Path.Combine(_dir, "repo", "bin");
        Directory.CreateDirectory(start);
        Directory.CreateDirectory(Path.Combine(_dir, "repo", ".git"));
        var found = EngineSettings.FindDevelopmentPython(_ => null, start);
        Assert.True(Path.IsPathFullyQualified(found));
        Assert.Equal(Path.Combine(start, EngineSettings.DevPythonRelativePath), found);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DevelopmentPython_StopsAtRepositoryRoot(bool gitIsFile)
    {
        // Un venv sopra la radice del repository (.git cartella, o file come nelle worktree) non si usa.
        var outside = Path.Combine(_dir, EngineSettings.DevPythonRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, "");
        var repo = Path.Combine(_dir, "repo");
        var start = Path.Combine(repo, "app", "bin");
        Directory.CreateDirectory(start);
        if (gitIsFile) File.WriteAllText(Path.Combine(repo, ".git"), "gitdir: altrove");
        else Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Assert.Equal(Path.Combine(start, EngineSettings.DevPythonRelativePath),
            EngineSettings.FindDevelopmentPython(_ => null, start));
        // Il venv nella radice stessa del repository invece si', anche se .git e' li' accanto.
        var inside = Path.Combine(repo, EngineSettings.DevPythonRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(inside)!);
        File.WriteAllText(inside, "");
        Assert.Equal(inside, EngineSettings.FindDevelopmentPython(_ => null, start));
    }

    [Fact]
    public void Load_MissingFile_ReturnsDefaults()
    {
        var s = EngineSettings.Load(Path.Combine(_dir, "no.json"), @"C:\log", TestCatalog.Default);
        Assert.Equal(EngineSettings.DefaultPythonPath, s.PythonPath);
        // -P: la cartella corrente non entra in sys.path (Python >= 3.11).
        Assert.Equal(["-P", "-m", "removebg"], s.EngineArgs);
        Assert.Equal(@"C:\log", s.LogDirectory);
        // La cartella di lavoro predefinita e' quella del file di impostazioni, cioe' dell'exe.
        Assert.Equal(_dir, s.WorkingDirectory);
    }

    [Fact]
    public void Load_ReadsOverrides()
    {
        var p = Path.Combine(_dir, "s.json");
        File.WriteAllText(p, "{\"PythonPath\":\"X:\\\\py.exe\",\"EngineArgs\":[\"a\"],\"WorkingDirectory\":\"Y:\\\\w\"}");
        var s = EngineSettings.Load(p, @"C:\log", TestCatalog.Default);
        Assert.Equal(@"X:\py.exe", s.PythonPath);
        Assert.Equal(["a"], s.EngineArgs);
        Assert.Equal(@"C:\log", s.LogDirectory);
        Assert.Equal(@"Y:\w", s.WorkingDirectory);
    }

    [Fact]
    public void Load_KeysAreCaseInsensitive()
    {
        var p = Path.Combine(_dir, "s.json");
        File.WriteAllText(p, "{\"pythonpath\":\"X:\\\\py.exe\",\"workingDirectory\":\"Y:\\\\w\"}");
        var s = EngineSettings.Load(p, @"C:\log", TestCatalog.Default);
        Assert.Equal(@"X:\py.exe", s.PythonPath);
        Assert.Equal(@"Y:\w", s.WorkingDirectory);
    }

    [Fact]
    public void Load_UnknownKey_ThrowsWithPathAndKey()
    {
        // Un campo scritto male verrebbe ignorato in silenzio e l'utente userebbe un Python diverso.
        var p = Path.Combine(_dir, "s.json");
        File.WriteAllText(p, "{\"PyhtonPath\":\"X:\\\\py.exe\"}");
        var ex = Assert.Throws<SettingsFileException>(() => EngineSettings.Load(p, @"C:\log", TestCatalog.Default));
        // All'utente la frase breve; il percorso e il campo sbagliato stanno nel testo per il log.
        Assert.Equal("Errore nel file di configurazione. Dettagli nel log.", ex.Message);
        Assert.Contains(p, ex.LogText);
        Assert.Contains("PyhtonPath", ex.LogText);
    }

    [Fact]
    public void Load_InvalidFile_ThrowsWithPath()
    {
        var p = Path.Combine(_dir, "bad.json");
        File.WriteAllText(p, "{ non json");
        var ex = Assert.Throws<SettingsFileException>(() => EngineSettings.Load(p, @"C:\log", TestCatalog.Default));
        Assert.Contains(p, ex.LogText);
    }
}
