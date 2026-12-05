using System.Collections.Concurrent;

namespace BackDropped.Core.Tests;

public sealed class NvidiaSupportTests : IDisposable
{
    private const long GB = 1024L * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rb-nv-" + Guid.NewGuid().ToString("N"));
    private string Runtime => Path.Combine(_root, "runtime");
    private string Logs => Path.Combine(_root, "logs");

    public NvidiaSupportTests()
    {
        Directory.CreateDirectory(Path.Combine(Runtime, "python"));
        File.WriteAllText(Path.Combine(Runtime, "python", "python.exe"), "");
        File.WriteAllText(Path.Combine(Runtime, "gpu-requirements.lock"), "torch==0 --hash=sha256:00\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    // ---- rilevamento ----

    [Fact]
    public void Detection_PicksTheNvidiaWithMostMemory()
    {
        var card = NvidiaDetection.Pick([
            new GpuAdapterInfo("Intel UHD", 0x8086, 128 * 1024 * 1024),
            new GpuAdapterInfo("Quadro P620", 0x10DE, 2 * GB),
            new GpuAdapterInfo("RTX 4070", 0x10DE, 12 * GB),
            new GpuAdapterInfo("Microsoft Basic Render Driver", 0x1414, 0),
        ]);
        Assert.NotNull(card);
        Assert.Equal("RTX 4070", card!.Name);
        Assert.Equal(12 * GB, card.MemoryBytes);
    }

    [Fact]
    public void Detection_NoNvidia_Null()
    {
        Assert.Null(NvidiaDetection.Pick([new GpuAdapterInfo("AMD Radeon", 0x1002, 8 * GB)]));
    }

    [Theory]
    [InlineData(0L, NvidiaAdvice.None)]
    [InlineData(2L, NvidiaAdvice.ForcedOnly)]
    [InlineData(6L, NvidiaAdvice.Recommended)]
    [InlineData(24L, NvidiaAdvice.Recommended)]
    public void Advice_SixGigabytesThreshold_AsTheEngine(long gb, NvidiaAdvice expected)
    {
        var card = gb == 0 ? null : new NvidiaCard("X", gb * GB);
        Assert.Equal(expected, NvidiaDetection.AdviceFor(card));
    }

    [Fact]
    public void Advice_JustUnderSix_IsForcedOnly()
    {
        Assert.Equal(NvidiaAdvice.ForcedOnly, NvidiaDetection.AdviceFor(new NvidiaCard("X", 6 * GB - 1)));
    }

    [Fact]
    public void Texts_CardDescription()
    {
        Assert.Equal("Quadro P620 · 2 GB", NvidiaTexts.Card(new NvidiaCard("Quadro P620", 2 * GB)));
        Assert.Equal("RTX 3060 · 11,9 GB", NvidiaTexts.Card(new NvidiaCard("RTX 3060", (long)(11.9 * GB))));
    }

    [Fact]
    public void Detect_DoesNotThrow()
    {
        // Sulla macchina vera: qualunque esito, ma mai un'eccezione (niente DXGI = nessuna scheda).
        var adapters = NvidiaDetection.Adapters();
        Assert.NotNull(adapters);
    }

    // ---- runtime ----

    [Fact]
    public void Runtime_Paths()
    {
        var r = new NvidiaRuntime(Runtime);
        Assert.Equal(Path.Combine(Runtime, "gpu"), r.GpuDirectory);
        Assert.Equal(Path.Combine(Runtime, "gpu.tmp"), r.TempDirectory);
        Assert.Equal(Path.Combine(Runtime, "gpu-requirements.lock"), r.LockFile);
        Assert.Equal(Path.Combine(Runtime, "python", "python.exe"), r.PythonPath);
    }

    [Fact]
    public void Runtime_InstalledNeedsTorchAndMarker()
    {
        var r = new NvidiaRuntime(Runtime);
        Assert.False(r.IsInstalled);
        Directory.CreateDirectory(Path.Combine(r.GpuDirectory, "torch"));
        Assert.False(r.IsInstalled);
        File.WriteAllText(Path.Combine(r.GpuDirectory, ".completo"), "");
        Assert.True(r.IsInstalled);
    }

    [Fact]
    public void Runtime_PipArguments_AsTheContract()
    {
        var r = new NvidiaRuntime(Runtime);
        var args = r.PipArguments();
        Assert.Equal(["-m", "pip", "install", "--target", r.TempDirectory, "--require-hashes", "--no-deps", "-r", r.LockFile],
            args.Take(9));
        // Niente configurazione dell'utente ne' cache da 2,5 GB; avanzamento leggibile.
        Assert.Contains("--isolated", args);
        Assert.Contains("--no-cache-dir", args);
        Assert.Equal("raw", args[args.ToList().IndexOf("--progress-bar") + 1]);
    }

    [Fact]
    public void Runtime_CompleteInstall_RenamesAndMarks()
    {
        var r = new NvidiaRuntime(Runtime);
        Directory.CreateDirectory(Path.Combine(r.TempDirectory, "torch"));
        // Un gpu\ rimasto a meta' (senza .completo) si sostituisce.
        Directory.CreateDirectory(Path.Combine(r.GpuDirectory, "vecchio"));
        r.CompleteInstall();
        Assert.True(r.IsInstalled);
        Assert.False(Directory.Exists(r.TempDirectory));
        Assert.False(Directory.Exists(Path.Combine(r.GpuDirectory, "vecchio")));
    }

    [Fact]
    public void Runtime_Remove()
    {
        var r = new NvidiaRuntime(Runtime);
        Directory.CreateDirectory(Path.Combine(r.GpuDirectory, "torch"));
        File.WriteAllText(Path.Combine(r.GpuDirectory, ".completo"), "");
        File.WriteAllText(Path.Combine(r.GpuDirectory, "torch", "x.dll"), "1234");
        Assert.Equal(4, r.SizeBytes());
        Directory.CreateDirectory(r.TempDirectory);
        r.Remove();
        Assert.False(r.IsInstalled);
        Assert.False(Directory.Exists(r.GpuDirectory));
        Assert.False(Directory.Exists(r.TempDirectory));
        Assert.Equal(0, r.SizeBytes());
    }

    [Fact]
    public void Runtime_JunctionInside_NotMeasuredNorTouchedByTheReadOnlyFallback()
    {
        // Una giunzione dentro gpu o gpu.tmp che punta fuori: SizeBytes non la conta e il ripiego per i file di
        // sola lettura (toglie gli attributi) non entra nel bersaglio. Il collegamento stesso si toglie.
        var r = new NvidiaRuntime(Runtime);
        var target = Path.Combine(_root, "bersaglio");
        Directory.CreateDirectory(target);
        var outside = Path.Combine(target, "fuori.bin");
        File.WriteAllText(outside, "1234567890");
        File.SetAttributes(outside, FileAttributes.ReadOnly);
        try
        {
            Directory.CreateDirectory(Path.Combine(r.GpuDirectory, "torch"));
            File.WriteAllText(Path.Combine(r.GpuDirectory, "torch", "x.dll"), "1234");
            TestJunction.Create(Path.Combine(r.GpuDirectory, "z-collegamento"), target);
            Assert.Equal(4, r.SizeBytes());

            // Un file di sola lettura in gpu.tmp fa fallire Directory.Delete e scatta il ripiego.
            Directory.CreateDirectory(r.TempDirectory);
            var readOnly = Path.Combine(r.TempDirectory, "a-sola-lettura.txt");
            File.WriteAllText(readOnly, "x");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            TestJunction.Create(Path.Combine(r.TempDirectory, "z-collegamento"), target);
            r.DiscardTemp();

            Assert.False(Directory.Exists(r.TempDirectory));
            Assert.True(File.GetAttributes(outside).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal("1234567890", File.ReadAllText(outside));
        }
        finally
        {
            // Prima il collegamento, poi il bersaglio: Dispose cancella _root in ordine alfabetico, e una
            // giunzione rimasta senza bersaglio non si lascia togliere da Directory.Delete ricorsivo.
            var link = Path.Combine(r.GpuDirectory, "z-collegamento");
            if (Directory.Exists(link)) Directory.Delete(link);
            File.SetAttributes(outside, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Runtime_CheckBeforeInstall()
    {
        var r = new NvidiaRuntime(Runtime);
        Assert.Null(r.CheckBeforeInstall(freeBytes: 50 * GB));
        Assert.StartsWith("Spazio insufficiente", r.CheckBeforeInstall(freeBytes: 1 * GB));
        File.Delete(r.LockFile);
        Assert.Equal("File dell'app mancanti. Reinstalla l'app.", r.CheckBeforeInstall(freeBytes: 50 * GB));
    }

    // ---- righe di pip ----

    [Theory]
    [InlineData("Collecting torch==2.7.1+cu126 (from -r x.lock (line 3))", "torch")]
    [InlineData("Collecting torchvision==0.22.1+cu126", "torchvision")]
    [InlineData("  Collecting six==1.17.0", "six")]
    public void PipLine_Collecting(string line, string package)
    {
        Assert.Equal(package, PipLine.Package(line));
    }

    [Fact]
    public void PipLine_Progress()
    {
        Assert.Equal((10L, 200L), PipLine.Progress("Progress 10 of 200"));
        Assert.Null(PipLine.Progress("Progress dieci"));
        Assert.Null(PipLine.Package("Successfully installed torch"));
        Assert.True(PipLine.IsUnpacking("Installing collected packages: torch, torchvision"));
        Assert.False(PipLine.IsUnpacking("Collecting torch"));
    }

    [Theory]
    [InlineData("WARNING: Retrying (Retry(total=4...)) after connection broken by 'NewConnectionError(...)'", true)]
    [InlineData("ERROR: Could not install packages due to an OSError: HTTPSConnectionPool(host='download.pytorch.org', port=443): Max retries exceeded", true)]
    [InlineData("ERROR: THESE PACKAGES DO NOT MATCH THE HASHES FROM THE REQUIREMENTS FILE.", false)]
    public void PipLine_Network(string line, bool network)
    {
        Assert.Equal(network, PipLine.IsNetworkError(line));
    }

    // ---- gestione, con un pip finto ----

    private string FakePip(string scenario)
    {
        var script = Path.Combine(_root, "fake_pip.py");
        File.WriteAllText(script, """
            import os, sys, time
            scenario, target = sys.argv[1], sys.argv[2]
            print("Collecting torch==2.7.1+cu126 (from -r gpu-requirements.lock (line 2))", flush=True)
            print("Progress 0 of 100", flush=True)
            # pip scrive i suoi temporanei in TEMP: l'app deve averlo puntato a una cartella sua.
            temp = os.environ["TEMP"]
            os.makedirs(os.path.join(temp, "pip-unpack-x"), exist_ok=True)
            open(os.path.join(temp, "pip-unpack-x", "pezzo.bin"), "w").write("x")
            open(os.path.join(os.path.dirname(target), "temp-visto.txt"), "w").write(temp)
            if scenario == "lento":
                time.sleep(60)
            print("Progress 100 of 100", flush=True)
            if scenario == "rete":
                print("ERROR: Could not install packages: Max retries exceeded with url", file=sys.stderr, flush=True)
                sys.exit(1)
            if scenario == "hash":
                print("ERROR: THESE PACKAGES DO NOT MATCH THE HASHES FROM THE REQUIREMENTS FILE.", file=sys.stderr, flush=True)
                sys.exit(1)
            os.makedirs(os.path.join(target, "torch"), exist_ok=True)
            open(os.path.join(target, "torch", "__init__.py"), "w").write("x = 1\n")
            print("Installing collected packages: torch", flush=True)
            print("Successfully installed torch-2.7.1+cu126", flush=True)
            """);
        return script;
    }

    private (NvidiaManager Manager, QueueController Controller, ConcurrentQueue<string> Calls) Manager(string scenario)
    {
        var controller = new QueueController(new BatchQueue(), (_, _, _) => throw new InvalidOperationException("nessun lotto"), null);
        var calls = new ConcurrentQueue<string>();
        var runtime = new NvidiaRuntime(Runtime);
        var python = TestEngine.Settings("ok", Logs).PythonPath;
        var manager = new NvidiaManager(controller, runtime, () => Logs, onEvent =>
        {
            calls.Enqueue("install");
            return PipInstallRunner.Start(runtime, Logs, onEvent, python, [FakePip(scenario), scenario, runtime.TempDirectory]);
        }, freeBytes: _ => 50 * GB);
        return (manager, controller, calls);
    }

    private static async Task Within(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(Timeout));
        Assert.True(finished == task, "il pip finto non e' terminato entro 30 s");
        await task;
    }

    [Fact]
    public async Task Install_Ok_RenamesMarksAndReportsInstalled()
    {
        var (m, _, _) = Manager("ok");
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
        var package = "";
        var unpacking = false;
        m.Changed += (_, _) =>
        {
            var state = m.State;
            if (state.Package is { } p) package = p;
            unpacking |= state.Unpacking;
        };
        await Within(m.Install());
        Assert.Equal(NvidiaStatus.Installed, m.State.Status);
        Assert.Null(m.Error);
        Assert.Equal("torch", package);
        Assert.True(unpacking);
        var r = new NvidiaRuntime(Runtime);
        Assert.True(r.IsInstalled);
        Assert.False(Directory.Exists(r.TempDirectory));
        // Le righe di pip vanno nel log.
        var log = Assert.Single(Directory.GetFiles(Logs, "nvidia-*.log"));
        Assert.Contains("Successfully installed", File.ReadAllText(log));
    }

    [Fact]
    public async Task Install_NetworkError_MessageAboutTheConnection()
    {
        var (m, _, _) = Manager("rete");
        await Within(m.Install());
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
        Assert.Equal(NvidiaTexts.NetworkError, m.Error);
        Assert.False(Directory.Exists(new NvidiaRuntime(Runtime).TempDirectory));
    }

    [Fact]
    public async Task Install_OtherError_Generic()
    {
        var (m, _, _) = Manager("hash");
        await Within(m.Install());
        Assert.Equal(NvidiaTexts.InstallFailed, m.Error);
        Assert.False(new NvidiaRuntime(Runtime).IsInstalled);
    }

    [Fact]
    public async Task Install_Cancel_KillsPipAndCleansUp()
    {
        var (m, _, _) = Manager("lento");
        var started = new TaskCompletionSource();
        m.Changed += (_, _) => { if (m.State.Status == NvidiaStatus.Installing) started.TrySetResult(); };
        var install = m.Install();
        await Within(started.Task);
        m.Cancel();
        await Within(install);
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
        Assert.Null(m.Error);
        Assert.False(Directory.Exists(new NvidiaRuntime(Runtime).TempDirectory));
    }

    [Fact]
    public async Task Install_SecondClick_SameTask()
    {
        var (m, _, calls) = Manager("ok");
        var a = m.Install();
        var b = m.Install();
        Assert.Same(a, b);
        await Within(a);
        Assert.Single(calls);
    }

    [Fact]
    public async Task Install_NoSpace_FailsWithoutStarting()
    {
        var controller = new QueueController(new BatchQueue(), (_, _, _) => throw new InvalidOperationException(), null);
        var started = false;
        var m = new NvidiaManager(controller, new NvidiaRuntime(Runtime), () => Logs,
            _ => { started = true; throw new InvalidOperationException(); }, freeBytes: _ => GB);
        await Within(m.Install());
        Assert.False(started);
        Assert.StartsWith("Spazio insufficiente", m.Error);
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
    }

    [Fact]
    public async Task Remove_DeletesAndReportsNotInstalled()
    {
        var (m, _, _) = Manager("ok");
        await Within(m.Install());
        Assert.Null(await m.RemoveAsync());
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
        Assert.False(Directory.Exists(new NvidiaRuntime(Runtime).GpuDirectory));
    }

    // ---- I1: il download gira accanto a foto e comandi, lo scambio aspetta il motore fermo ----

    private (NvidiaManager Manager, QueueController Controller, BatchQueue Queue, ConcurrentQueue<string> Calls) ManagerWithBatches(string scenario)
    {
        var queue = new BatchQueue();
        var controller = new QueueController(queue,
            (batch, files, onEvent) => EngineRunner.Start(TestEngine.Settings("slow", Logs), batch.Preset, files, onEvent), null);
        var calls = new ConcurrentQueue<string>();
        var runtime = new NvidiaRuntime(Runtime);
        var python = TestEngine.Settings("ok", Logs).PythonPath;
        var manager = new NvidiaManager(controller, runtime, () => Logs, onEvent =>
        {
            calls.Enqueue(controller.IsBusy ? "install con un lotto in corso" : "install");
            return PipInstallRunner.Start(runtime, Logs, onEvent, python, [FakePip(scenario), scenario, runtime.TempDirectory]);
        }, freeBytes: _ => 50 * GB);
        return (manager, controller, queue, calls);
    }

    // Il download e' finito (pip uscito, gpu.tmp pronto) quando il log di pip lo dice.
    private async Task WaitDownloaded()
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Directory.Exists(Logs) && Directory.GetFiles(Logs, "nvidia-*.log").Any(f => ReadShared(f).Contains("[app] download finito")))
                return;
            await Task.Delay(50);
        }
        Assert.Fail("il download finto non e' finito entro 30 s");

        static string ReadShared(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    [Fact]
    public async Task Install_WithABatchRunning_DownloadsAtOnce_SwapsOnlyAfterTheBatch()
    {
        // Primo avvio dopo l'installazione: le foto del menu sono gia' in corso quando parte il download
        // chiesto dall'installer. Il download non le aspetta e loro non aspettano il download.
        // Il lotto e' tenuto fermo da un segnale (non da un motore lento): nessuna gara sui tempi.
        var queue = new BatchQueue();
        var batchExit = new TaskCompletionSource<EngineExit>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new QueueController(queue, (_, _, _) => new BlockingRunner(batchExit.Task), null);
        var calls = new ConcurrentQueue<string>();
        var runtime = new NvidiaRuntime(Runtime);
        var python = TestEngine.Settings("ok", Logs).PythonPath;
        var m = new NvidiaManager(controller, runtime, () => Logs, onEvent =>
        {
            calls.Enqueue(controller.IsBusy ? "install con un lotto in corso" : "install");
            return PipInstallRunner.Start(runtime, Logs, onEvent, python, [FakePip("ok"), "ok", runtime.TempDirectory]);
        }, freeBytes: _ => 50 * GB);
        var batchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Finished += (_, _) => batchDone.TrySetResult();
        controller.Enqueue(new LaunchRequest("normale", ["a.jpg", "b.jpg"]));
        Assert.True(controller.IsBusy);

        var install = m.Install();
        Assert.Equal(["install con un lotto in corso"], calls);
        Assert.Equal(NvidiaStatus.Installing, m.State.Status);
        Assert.True(controller.HasDownloadTask);

        await WaitDownloaded();
        var r = new NvidiaRuntime(Runtime);
        // Scaricato mentre il motore lavora: gpu.tmp resta da parte finche' il lotto non finisce.
        Assert.True(controller.IsBusy);
        Assert.True(r.IsDownloaded);
        Assert.False(r.IsInstalled);
        Assert.False(install.IsCompleted);

        batchExit.SetResult(new EngineExit(0, true, ""));
        await Within(batchDone.Task);
        await Within(install);
        Assert.Equal(NvidiaStatus.Installed, m.State.Status);
        Assert.Null(m.Error);
        Assert.True(r.IsInstalled);
        Assert.False(Directory.Exists(r.TempDirectory));
    }

    [Fact]
    public async Task Batch_EnqueuedDuringTheDownload_StartsAtOnce_WithoutTheWaitingLine()
    {
        // «Puoi continuare a usare l'app»: una foto aggiunta durante il download parte subito, col processore.
        var (m, controller, _, _) = ManagerWithBatches("lento");
        var started = new TaskCompletionSource();
        m.Changed += (_, _) => { if (m.State.Status == NvidiaStatus.Installing) started.TrySetResult(); };
        var install = m.Install();
        await Within(started.Task);

        var batchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Finished += (_, _) => batchDone.TrySetResult();
        controller.Enqueue(new LaunchRequest("normale", ["a.jpg"]));
        Assert.True(controller.IsBusy);
        Assert.NotEqual(QueueController.WaitingForTaskStatus, controller.StatusLine);
        await Within(batchDone.Task);
        Assert.Equal(NvidiaStatus.Installing, m.State.Status);

        m.Cancel();
        await Within(install);
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
        Assert.Null(m.Error);
        Assert.False(Directory.Exists(new NvidiaRuntime(Runtime).TempDirectory));
        Assert.False(controller.HasEngineTask);
    }

    [Fact]
    public async Task Install_DownloadsAlongsideARunningEngineTask_SwapWaitsForIt()
    {
        // Lo scambio gpu.tmp → gpu resta nella coda dei comandi: mai con un motore vivo.
        var (m, controller, calls) = Manager("ok");
        var blocker = new TaskCompletionSource<EngineExit>();
        var running = controller.RunEngineTask("modelli", _ => new BlockingRunner(blocker.Task), _ => { });
        var install = m.Install();
        Assert.Single(calls);
        await WaitDownloaded();
        var r = new NvidiaRuntime(Runtime);
        Assert.True(r.IsDownloaded);
        Assert.False(r.IsInstalled);
        Assert.Equal(NvidiaStatus.Installing, m.State.Status);
        Assert.True(m.State.Unpacking);

        blocker.SetResult(new EngineExit(0, true, ""));
        await Within(install);
        Assert.Equal(NvidiaStatus.Installed, m.State.Status);
        Assert.True(r.IsInstalled);
        await running.Completion;
    }

    [Fact]
    public async Task Install_CancelWhileWaitingForTheSwap_DiscardsTheDownload()
    {
        var (m, controller, _) = Manager("ok");
        var blocker = new TaskCompletionSource<EngineExit>();
        var running = controller.RunEngineTask("modelli", _ => new BlockingRunner(blocker.Task), _ => { });
        var install = m.Install();
        await WaitDownloaded();
        m.Cancel();
        await Within(install);
        var r = new NvidiaRuntime(Runtime);
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
        Assert.Null(m.Error);
        Assert.False(r.IsInstalled);
        Assert.False(Directory.Exists(r.TempDirectory));
        blocker.SetResult(new EngineExit(0, true, ""));
        await running.Completion;
    }

    [Fact]
    public async Task Shutdown_StopsTheDownloadRunningAlongside()
    {
        var (m, controller, _) = Manager("lento");
        var started = new TaskCompletionSource();
        m.Changed += (_, _) => { if (m.State.Status == NvidiaStatus.Installing) started.TrySetResult(); };
        var install = m.Install();
        await Within(started.Task);
        Assert.True(controller.HasDownloadTask);
        await Within(controller.ShutdownAsync());
        await Within(install);
        Assert.False(controller.HasEngineTask);
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
        Assert.Null(m.Error);
        Assert.False(Directory.Exists(new NvidiaRuntime(Runtime).TempDirectory));
    }

    // ---- N1: un errore tra download e scambio non lascia l'installazione «in corso» ----

    [Fact]
    public async Task Install_WhenFinishingThrows_ReportsAFailure_AndAllowsANewInstall()
    {
        var (m, _, calls) = Manager("ok");
        m.Changed += (_, _) =>
        {
            // Un gestore che lancia sul passaggio dal download allo scambio: lo stesso Raise dentro Finish.
            var state = m.State;
            if (state.Status == NvidiaStatus.Installing && state.Unpacking) throw new InvalidOperationException("gestore rotto");
        };
        var first = m.Install();
        await Within(first);
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
        Assert.Equal(NvidiaTexts.InstallFailed, m.Error);

        // Niente «Installing» rimasto appeso: Install riparte con un'installazione nuova.
        var second = m.Install();
        Assert.NotSame(first, second);
        await Within(second);
        Assert.Equal(2, calls.Count);
    }

    // ---- temporanei di pip nella cartella dati dell'app, cancellati sempre ----

    [Fact]
    public void PipTempRoot_DefaultsUnderRuntime_AndCanBeSet()
    {
        Assert.Equal(Path.Combine(Runtime, "gpu.pip-tmp"), new NvidiaRuntime(Runtime).PipTempRoot);
        Assert.Equal(Path.Combine(_root, "dati"), new NvidiaRuntime(Runtime, Path.Combine(_root, "dati")).PipTempRoot);
    }

    [Fact]
    public async Task Install_PipTemp_IsOurFolder_AndRemovedAfterSuccess()
    {
        var (m, _, _) = Manager("ok");
        await Within(m.Install());
        var r = new NvidiaRuntime(Runtime);
        var seen = File.ReadAllText(Path.Combine(Runtime, "temp-visto.txt"));
        Assert.StartsWith(r.PipTempRoot + Path.DirectorySeparatorChar, seen);
        Assert.Empty(Directory.EnumerateFileSystemEntries(r.PipTempRoot));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("rete")]
    public async Task Install_PipTemp_IsRemovedAfterAnError(string scenario)
    {
        var (m, _, _) = Manager(scenario);
        await Within(m.Install());
        Assert.Empty(Directory.EnumerateFileSystemEntries(new NvidiaRuntime(Runtime).PipTempRoot));
    }

    [Fact]
    public async Task Install_PipTemp_IsRemovedAfterCancel()
    {
        var (m, _, _) = Manager("lento");
        var started = new TaskCompletionSource();
        m.Changed += (_, _) => { if (m.State.Status == NvidiaStatus.Installing) started.TrySetResult(); };
        var install = m.Install();
        await Within(started.Task);
        var r = new NvidiaRuntime(Runtime);
        // Il pip finto ha gia' scritto il suo pezzo in TEMP prima di mettersi ad aspettare.
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline
            && !(Directory.Exists(r.PipTempRoot) && Directory.EnumerateFiles(r.PipTempRoot, "pezzo.bin", SearchOption.AllDirectories).Any()))
            await Task.Delay(50);
        Assert.NotEmpty(Directory.EnumerateFiles(r.PipTempRoot, "pezzo.bin", SearchOption.AllDirectories));
        m.Cancel();
        await Within(install);
        Assert.Empty(Directory.EnumerateFileSystemEntries(r.PipTempRoot));
    }

    [Fact]
    public async Task Startup_RemovesStalePipTemps_WithoutFollowingJunctions()
    {
        var r = new NvidiaRuntime(Runtime);
        var stale = Path.Combine(r.PipTempRoot, "vecchia");
        Directory.CreateDirectory(Path.Combine(stale, "pip-unpack-y"));
        File.WriteAllText(Path.Combine(stale, "pip-unpack-y", "pezzo.bin"), "x");
        var outside = Path.Combine(_root, "fuori");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "intoccabile.txt"), "x");
        var link = Path.Combine(stale, "collegamento");
        TestJunction.Create(link, outside);

        var controller = new QueueController(new BatchQueue(), (_, _, _) => throw new InvalidOperationException(), null);
        _ = new NvidiaManager(controller, r, () => Logs, freeBytes: _ => 50 * GB);
        var deadline = DateTime.UtcNow + Timeout;
        while (Directory.Exists(stale) && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.False(Directory.Exists(stale));
        Assert.True(File.Exists(Path.Combine(outside, "intoccabile.txt")));
    }

    // ---- aggiornamento del supporto dopo un aggiornamento dell'app ----

    private const string TestLock = "torch==0 --hash=sha256:00\n";

    private static string Sha256(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private NvidiaRuntime InstalledWithMarker(string marker)
    {
        var r = new NvidiaRuntime(Runtime);
        Directory.CreateDirectory(Path.Combine(r.GpuDirectory, "torch"));
        File.WriteAllText(Path.Combine(r.GpuDirectory, ".completo"), marker);
        return r;
    }

    [Fact]
    public void Runtime_CompleteInstall_WritesTheLockHash()
    {
        var r = new NvidiaRuntime(Runtime);
        Directory.CreateDirectory(Path.Combine(r.TempDirectory, "torch"));
        r.CompleteInstall();
        Assert.Equal(Sha256(TestLock), File.ReadAllText(Path.Combine(r.GpuDirectory, ".completo")).Trim());
        Assert.True(r.IsInstalled);
        Assert.False(r.NeedsUpdate);
    }

    [Fact]
    public async Task Runtime_PrepareInstall_MovesTheOldTempAside_DeletesItInTheBackground()
    {
        // gpu.tmp puo' pesare gigabyte: PrepareInstall (thread della finestra, sotto lock) fa solo un rename.
        var r = new NvidiaRuntime(Runtime);
        Directory.CreateDirectory(Path.Combine(r.TempDirectory, "torch"));
        File.WriteAllText(Path.Combine(r.TempDirectory, "torch", "a.pyd"), "x");
        r.PrepareInstall();
        Assert.False(Directory.Exists(r.TempDirectory));
        var deadline = DateTime.UtcNow + Timeout;
        while (Directory.GetDirectories(Runtime, NvidiaRuntime.AsidePrefix + "*").Length > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.Empty(Directory.GetDirectories(Runtime, NvidiaRuntime.AsidePrefix + "*"));
    }

    [Fact]
    public void Runtime_CompleteInstall_UsesTheLockSeenBeforeThePipRun()
    {
        // Un lock cambiato durante il download non inganna: vale l'hash letto in PrepareInstall.
        var r = new NvidiaRuntime(Runtime);
        r.PrepareInstall();
        File.WriteAllText(r.LockFile, "torch==1 --hash=sha256:11\n");
        Directory.CreateDirectory(Path.Combine(r.TempDirectory, "torch"));
        r.CompleteInstall();
        Assert.Equal(Sha256(TestLock), File.ReadAllText(Path.Combine(r.GpuDirectory, ".completo")).Trim());
        Assert.True(r.IsInstalled);
        Assert.True(r.NeedsUpdate);
    }

    [Fact]
    public void Runtime_NeedsUpdate_WhenTheLockChanged()
    {
        var r = InstalledWithMarker(Sha256("torch==0 --hash=sha256:99\n"));
        Assert.True(r.IsInstalled);
        Assert.True(r.NeedsUpdate);
    }

    [Theory]
    [InlineData("")]
    [InlineData("2025-01-01T10:00:00+01:00")]
    public void Runtime_NeedsUpdate_WhenTheMarkerHasNoValidHash(string marker)
    {
        var r = InstalledWithMarker(marker);
        Assert.True(r.IsInstalled);
        Assert.True(r.NeedsUpdate);
    }

    [Fact]
    public void Runtime_NeedsUpdate_WhenTheLockIsMissing()
    {
        var r = InstalledWithMarker(Sha256(TestLock));
        File.Delete(r.LockFile);
        Assert.True(r.IsInstalled);
        Assert.True(r.NeedsUpdate);
    }

    [Fact]
    public void Runtime_SameLock_IsPlainInstalled()
    {
        var r = InstalledWithMarker(Sha256(TestLock).ToUpperInvariant() + "\r\n");
        Assert.True(r.IsInstalled);
        Assert.False(r.NeedsUpdate);
    }

    // ---- scambio e rimozione senza stati parziali ----

    private NvidiaRuntime FastRuntime() => new(Runtime) { MoveAttempts = 2, MoveDelay = TimeSpan.FromMilliseconds(10) };

    private static string[] Asides(NvidiaRuntime r) =>
        Directory.GetDirectories(r.RuntimeDirectory, NvidiaRuntime.AsidePrefix + "*");

    [Fact]
    public void CompleteInstall_MoveFails_RestoresTheOldGpuWithItsMarker()
    {
        var r = FastRuntime();
        var old = InstalledWithMarker("vecchio-marcatore");
        File.WriteAllText(Path.Combine(old.GpuDirectory, "torch", "vecchio.txt"), "1");
        Directory.CreateDirectory(Path.Combine(r.TempDirectory, "torch"));
        // Un file aperto dentro gpu.tmp (antivirus, indicizzatore) impedisce di rinominare la cartella.
        using var held = new FileStream(Path.Combine(r.TempDirectory, "torch", "x.dll"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        Assert.ThrowsAny<IOException>(() => r.CompleteInstall());

        Assert.True(r.IsInstalled);
        Assert.Equal("vecchio-marcatore", File.ReadAllText(Path.Combine(r.GpuDirectory, ".completo")));
        Assert.True(File.Exists(Path.Combine(r.GpuDirectory, "torch", "vecchio.txt")));
        Assert.Empty(Asides(r));
    }

    [Fact]
    public void CompleteInstall_OldGpuCannotBeMovedAside_StaysInstalledWithItsMarker()
    {
        var r = FastRuntime();
        var old = InstalledWithMarker("vecchio-marcatore");
        Directory.CreateDirectory(Path.Combine(r.TempDirectory, "torch"));
        // Un file aperto dentro il vecchio gpu (un motore, l'antivirus) impedisce di rinominarlo da parte.
        using var held = new FileStream(Path.Combine(old.GpuDirectory, "torch", "x.dll"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        Assert.ThrowsAny<IOException>(() => r.CompleteInstall());

        Assert.True(r.IsInstalled);
        Assert.Equal("vecchio-marcatore", File.ReadAllText(Path.Combine(r.GpuDirectory, ".completo")));
        Assert.Empty(Asides(r));
    }

    [Fact]
    public void Remove_GpuCannotBeMovedAside_StaysInstalledWithItsMarker()
    {
        var r = FastRuntime();
        InstalledWithMarker("marcatore");
        using var held = new FileStream(Path.Combine(r.GpuDirectory, "torch", "x.dll"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        Assert.ThrowsAny<IOException>(() => r.Remove());

        Assert.True(r.IsInstalled);
        Assert.Equal("marcatore", File.ReadAllText(Path.Combine(r.GpuDirectory, ".completo")));
    }

    [Fact]
    public void CompleteInstall_Ok_ReplacesAndLeavesNoAsideFolder()
    {
        var r = FastRuntime();
        var old = InstalledWithMarker("vecchio");
        File.WriteAllText(Path.Combine(old.GpuDirectory, "torch", "vecchio.txt"), "1");
        Directory.CreateDirectory(Path.Combine(r.TempDirectory, "torch"));
        r.CompleteInstall();
        Assert.True(r.IsInstalled);
        Assert.False(File.Exists(Path.Combine(r.GpuDirectory, "torch", "vecchio.txt")));
        Assert.Empty(Asides(r));
    }

    [Fact]
    public void QuarantineIncomplete_PartialGpuWithoutMarkerCannotShadowCpu()
    {
        var r = FastRuntime();
        Directory.CreateDirectory(Path.Combine(r.GpuDirectory, "torch"));
        File.WriteAllText(Path.Combine(r.GpuDirectory, "torch", "__init__.py"), "");
        r.QuarantineIncomplete();
        Assert.False(Directory.Exists(r.GpuDirectory));
        Assert.Single(Asides(r));
        r.DeleteAside();
        Assert.Empty(Asides(r));
    }

    [Fact]
    public void QuarantineIncomplete_LeavesACompleteGpuAlone()
    {
        var r = FastRuntime();
        InstalledWithMarker("x");
        r.QuarantineIncomplete();
        Assert.True(Directory.Exists(r.GpuDirectory));
        Assert.Empty(Asides(r));
    }

    [Fact]
    public void Manager_AtStart_QuarantinesAPartialGpu()
    {
        var gpu = Path.Combine(Runtime, "gpu", "torch");
        Directory.CreateDirectory(gpu);
        File.WriteAllText(Path.Combine(gpu, "__init__.py"), "");
        var (m, _, _) = Manager("ok");
        Assert.False(Directory.Exists(Path.Combine(Runtime, "gpu")));
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
    }

    [Fact]
    public void Remove_LeavesNoGpuFolderEvenIfDeletingTheAsideFails()
    {
        var r = FastRuntime();
        InstalledWithMarker("x");
        // Un residuo da parte con un file bloccato: la sua cancellazione fallisce, Remove no.
        var stale = Path.Combine(Runtime, NvidiaRuntime.AsidePrefix + "-vecchio");
        Directory.CreateDirectory(stale);
        using var held = new FileStream(Path.Combine(stale, "bloccato.dll"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        r.Remove();

        Assert.False(Directory.Exists(r.GpuDirectory));
        Assert.False(r.IsInstalled);
        Assert.True(Directory.Exists(stale));
    }

    [Fact]
    public void Runtime_NotInstalled_NeverNeedsUpdate()
    {
        Assert.False(new NvidiaRuntime(Runtime).NeedsUpdate);
    }

    [Fact]
    public void Manager_StartsInUpdateNeeded_StillInstalled()
    {
        InstalledWithMarker("vecchio");
        var (m, _, _) = Manager("ok");
        Assert.Equal(NvidiaStatus.UpdateNeeded, m.State.Status);
        Assert.True(m.IsInstalled);
    }

    [Fact]
    public async Task Manager_Update_ReinstallsAndEndsInstalled()
    {
        var old = InstalledWithMarker("vecchio");
        File.WriteAllText(Path.Combine(old.GpuDirectory, "torch", "vecchio.txt"), "1");
        var (m, _, calls) = Manager("ok");
        await Within(m.Install());
        Assert.Single(calls);
        Assert.Null(m.Error);
        Assert.Equal(NvidiaStatus.Installed, m.State.Status);
        Assert.False(File.Exists(Path.Combine(old.GpuDirectory, "torch", "vecchio.txt")));
        Assert.False(old.NeedsUpdate);
    }

    [Fact]
    public async Task Manager_Update_Failed_StaysUpdateNeededWithAnError()
    {
        InstalledWithMarker("vecchio");
        var (m, _, _) = Manager("rete");
        await Within(m.Install());
        Assert.Equal(NvidiaStatus.UpdateNeeded, m.State.Status);
        Assert.NotNull(m.Error);
        Assert.True(m.IsInstalled);
    }

    [Fact]
    public async Task Manager_UpToDate_InstallDoesNothing()
    {
        InstalledWithMarker(Sha256(TestLock));
        var (m, _, calls) = Manager("ok");
        Assert.Equal(NvidiaStatus.Installed, m.State.Status);
        await Within(m.Install());
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Manager_RemoveFromUpdateNeeded()
    {
        InstalledWithMarker("vecchio");
        var (m, _, _) = Manager("ok");
        Assert.Null(await m.RemoveAsync());
        Assert.Equal(NvidiaStatus.NotInstalled, m.State.Status);
    }

    [Fact]
    public void Unavailable_WithoutRuntime()
    {
        var controller = new QueueController(new BatchQueue(), (_, _, _) => throw new InvalidOperationException(), null);
        var m = new NvidiaManager(controller, null, () => Logs);
        Assert.Equal(NvidiaStatus.Unavailable, m.State.Status);
        Assert.False(m.IsInstalled);
    }

    private sealed class BlockingRunner(Task<EngineExit> exit) : IEngineRunner
    {
        public void Skip(int index) { }
        public void CancelAll() { }
        public Task<EngineExit> Completion => exit;
    }
}
