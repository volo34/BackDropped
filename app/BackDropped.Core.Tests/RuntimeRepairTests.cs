using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace BackDropped.Core.Tests;

public sealed class RuntimeRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rb-war-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = [];
    private static readonly byte[] Payload = Encoding.ASCII.GetBytes("finto installer del runtime");
    private static readonly string PayloadSha = Convert.ToHexStringLower(SHA256.HashData(Payload));

    private string TempRoot => Path.Combine(_root, "runtime-tmp");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (DirectoryNotFoundException) { }
    }

    private static RuntimeInstallerInfo Info(string? sha = null) =>
        new("2.7.0", new Uri("https://download.microsoft.com/prova/WindowsAppRuntimeInstall-x64.exe"), sha ?? PayloadSha);

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }

    private static FakeHandler Serving(byte[] body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(_ => new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });

    private RuntimeRepair Repair(HttpMessageHandler handler, Func<string, CancellationToken, Task<int>> run, string? sha = null) =>
        new(Info(sha), TempRoot, _log.Add, handler, run);

    // ---- fonte unica: il .json del Setup incorporato nella DLL ----

    [Fact]
    public void Current_IsTheSetupJson()
    {
        var fromFile = RuntimeInstallerInfo.Parse(new MemoryStream(Encoding.UTF8.GetBytes(
            AppLayoutTests.RepoFile("build", "windows-app-runtime.json"))));
        Assert.Equal(fromFile, RuntimeInstallerInfo.Current);
        Assert.Equal("download.microsoft.com", RuntimeInstallerInfo.Current.Url.Host);
        Assert.EndsWith("/" + RuntimeInstallerInfo.FileName, RuntimeInstallerInfo.Current.Url.AbsolutePath);
    }

    [Theory]
    [InlineData("http://download.microsoft.com/x.exe", "ed1ac8aa9497473389a288017c7fc352c382ba8df6c08f36ddb5815bff283b2a")]
    [InlineData("https://download.microsoft.com/x.exe", "ed1ac8aa")]
    [InlineData("https://download.microsoft.com/x.exe", "zz1ac8aa9497473389a288017c7fc352c382ba8df6c08f36ddb5815bff283b2a")]
    public void Parse_RejectsNonHttpsOrBadSha(string url, string sha)
    {
        var json = $"{{\"versione\":\"2.7.0\",\"url\":\"{url}\",\"sha256\":\"{sha}\"}}";
        Assert.Throws<InvalidDataException>(() => RuntimeInstallerInfo.Parse(new MemoryStream(Encoding.UTF8.GetBytes(json))));
    }

    // ---- testi ----

    [Fact]
    public void Texts_AsDecided()
    {
        Assert.Equal("Manca Windows App Runtime. Installarlo ora?", RuntimeRepairTexts.Ask);
        Assert.Equal("Installa", RuntimeRepairTexts.Install);
        Assert.Equal("Chiudi", RuntimeRepairTexts.Close);
        Assert.Equal("Serve una connessione a Internet.", RuntimeRepairTexts.MessageFor(RepairOutcome.NoNetwork));
        Assert.Equal("Download non riuscito. Riprova più tardi.", RuntimeRepairTexts.MessageFor(RepairOutcome.DownloadFailed));
        Assert.Equal("Installazione non riuscita. Dettagli nel log.", RuntimeRepairTexts.MessageFor(RepairOutcome.InstallFailed));
        Assert.Null(RuntimeRepairTexts.MessageFor(RepairOutcome.Installed));
        Assert.Null(RuntimeRepairTexts.MessageFor(RepairOutcome.Cancelled));
        foreach (var text in new[] { RuntimeRepairTexts.Ask, RuntimeRepairTexts.Downloading, RuntimeRepairTexts.Installing,
                     RuntimeRepairTexts.NoNetwork, RuntimeRepairTexts.DownloadFailed, RuntimeRepairTexts.InstallFailed })
            Assert.DoesNotContain("!", text);
    }

    // ---- errori di rete -> testo ----

    public static TheoryData<Exception> NoNetworkErrors() =>
    [
        new HttpRequestException(HttpRequestError.NameResolutionError, "nome", new SocketException((int)SocketError.HostNotFound)),
        new HttpRequestException(HttpRequestError.ConnectionError, "connessione"),
        new HttpRequestException("senza tipo", new SocketException((int)SocketError.NetworkUnreachable)),
        new IOException("letto a meta'", new SocketException((int)SocketError.ConnectionReset)),
        new HttpIOException(HttpRequestError.ResponseEnded, "risposta finita"),
        new TimeoutException("nessun dato"),
    ];

    [Theory]
    [MemberData(nameof(NoNetworkErrors))]
    public void Classify_NetworkErrors_NoNetwork(Exception ex) =>
        Assert.Equal(RepairOutcome.NoNetwork, RuntimeRepair.ClassifyDownloadError(ex));

    public static TheoryData<Exception> OtherErrors() =>
    [
        new HttpRequestException("404", null, HttpStatusCode.NotFound),
        new HttpRequestException(HttpRequestError.SecureConnectionError, "certificato"),
        new HttpRequestException(HttpRequestError.InvalidResponse, "risposta strana"),
        new InvalidDataException("troppo grande"),
        new UnauthorizedAccessException("disco"),
        new IOException("disco pieno"),
    ];

    [Theory]
    [MemberData(nameof(OtherErrors))]
    public void Classify_OtherErrors_DownloadFailed(Exception ex) =>
        Assert.Equal(RepairOutcome.DownloadFailed, RuntimeRepair.ClassifyDownloadError(ex));

    // ---- sha256 sul file bloccato ----

    [Fact]
    public void OpenVerified_RightSha_KeepsTheFileLockedAgainstChanges()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "x.exe");
        File.WriteAllBytes(file, Payload);
        using (var locked = RuntimeRepair.OpenVerified(file, PayloadSha.ToUpperInvariant(), out var actual))
        {
            Assert.NotNull(locked);
            Assert.Equal(PayloadSha, actual);
            Assert.Throws<IOException>(() => File.WriteAllBytes(file, [1, 2, 3]));
            Assert.Throws<IOException>(() => File.Delete(file));
            Assert.Throws<IOException>(() => File.Move(file, file + ".altro"));
            // Leggere (come fa CreateProcess) si puo'.
            using (var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Equal(Payload.Length, reader.Length);
        }
        File.Delete(file);
    }

    [Fact]
    public void OpenVerified_WrongSha_NullAndUnlocked()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "x.exe");
        File.WriteAllBytes(file, Payload);
        Assert.Null(RuntimeRepair.OpenVerified(file, new string('0', 64), out var actual));
        Assert.Equal(PayloadSha, actual);
        File.Delete(file);
    }

    // ---- il giro intero, con rete e installer finti ----

    [Fact]
    public async Task Run_Success_InstallerRunsOnTheLockedFile_ThenFolderGone()
    {
        var stages = new List<RepairStage>();
        string? ran = null;
        var outcome = await Repair(Serving(Payload), (file, _) =>
        {
            ran = file;
            Assert.Equal(Payload, File.ReadAllBytes(file));
            Assert.Throws<IOException>(() => File.WriteAllBytes(file, [0]));
            Assert.StartsWith(TempRoot + Path.DirectorySeparatorChar, file);
            Assert.Equal(RuntimeInstallerInfo.FileName, Path.GetFileName(file));
            return Task.FromResult(0);
        }).RunAsync(stages.Add, null, CancellationToken.None);

        Assert.Equal(RepairOutcome.Installed, outcome);
        Assert.NotNull(ran);
        Assert.Equal([RepairStage.Downloading, RepairStage.Installing], stages);
        Assert.False(Directory.Exists(TempRoot));
        Assert.Contains(_log, l => l.Contains("0x00000000"));
    }

    [Fact]
    public async Task Run_StaleFoldersFromInterruptedAttempts_Removed()
    {
        var stale = Path.Combine(TempRoot, "vecchio");
        Directory.CreateDirectory(stale);
        File.WriteAllText(Path.Combine(stale, RuntimeInstallerInfo.FileName), "resto");
        var outcome = await Repair(Serving(Payload), (_, _) => Task.FromResult(0)).RunAsync(null, null, CancellationToken.None);
        Assert.Equal(RepairOutcome.Installed, outcome);
        Assert.False(Directory.Exists(TempRoot));
    }

    [Fact]
    public async Task Run_WrongSha_DownloadFailed_InstallerNotRun_FolderGone()
    {
        var ran = false;
        var outcome = await Repair(Serving(Payload), (_, _) => { ran = true; return Task.FromResult(0); }, new string('a', 64))
            .RunAsync(null, null, CancellationToken.None);
        Assert.Equal(RepairOutcome.DownloadFailed, outcome);
        Assert.False(ran);
        Assert.False(Directory.Exists(TempRoot));
        Assert.Contains(_log, l => l.Contains(PayloadSha) && l.Contains(new string('a', 64)));
    }

    [Fact]
    public async Task Run_HttpError_DownloadFailed()
    {
        var outcome = await Repair(Serving([], HttpStatusCode.NotFound), (_, _) => Task.FromResult(0))
            .RunAsync(null, null, CancellationToken.None);
        Assert.Equal(RepairOutcome.DownloadFailed, outcome);
        Assert.False(Directory.Exists(TempRoot));
    }

    [Fact]
    public async Task Run_NoNetwork_NoNetwork()
    {
        var handler = new FakeHandler(_ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "Host sconosciuto",
            new SocketException((int)SocketError.HostNotFound)));
        var outcome = await Repair(handler, (_, _) => Task.FromResult(0)).RunAsync(null, null, CancellationToken.None);
        Assert.Equal(RepairOutcome.NoNetwork, outcome);
        Assert.False(Directory.Exists(TempRoot));
        Assert.Contains(_log, l => l.Contains("download.microsoft.com") && l.Contains("NoNetwork"));
    }

    [Fact]
    public async Task Run_InstallerExitCodeNotZero_InstallFailed()
    {
        var outcome = await Repair(Serving(Payload), (_, _) => Task.FromResult(unchecked((int)0x80073CF9)))
            .RunAsync(null, null, CancellationToken.None);
        Assert.Equal(RepairOutcome.InstallFailed, outcome);
        Assert.Contains(_log, l => l.Contains("0x80073CF9"));
        Assert.False(Directory.Exists(TempRoot));
    }

    [Fact]
    public async Task Run_InstallerNotStarted_InstallFailed()
    {
        var outcome = await Repair(Serving(Payload), (_, _) => throw new System.ComponentModel.Win32Exception(740))
            .RunAsync(null, null, CancellationToken.None);
        Assert.Equal(RepairOutcome.InstallFailed, outcome);
    }

    [Fact]
    public async Task Run_CancelledByUser_Cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ran = false;
        var outcome = await Repair(Serving(Payload), (_, _) => { ran = true; return Task.FromResult(0); })
            .RunAsync(null, null, cts.Token);
        Assert.Equal(RepairOutcome.Cancelled, outcome);
        Assert.False(ran);
        Assert.False(Directory.Exists(TempRoot));
    }

    [Fact]
    public async Task Run_CancelAfterDownload_InstallerNotStarted()
    {
        using var cts = new CancellationTokenSource();
        var ran = false;
        var repair = new RuntimeRepair(Info(), TempRoot, l => { _log.Add(l); if (l.StartsWith("sha256 verificato")) cts.Cancel(); },
            Serving(Payload), (_, _) => { ran = true; return Task.FromResult(0); });
        var outcome = await repair.RunAsync(null, null, cts.Token);
        Assert.Equal(RepairOutcome.Cancelled, outcome);
        Assert.False(ran);
        Assert.False(Directory.Exists(TempRoot));
    }

    [Fact]
    public async Task Run_InstallerNeverEnds_InstallFailedAfterTimeout()
    {
        var sawCancel = false;
        var repair = new RuntimeRepair(Info(), TempRoot, _log.Add, Serving(Payload), async (_, token) =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { sawCancel = true; throw; }
            return 0;
        }, installTimeout: TimeSpan.FromMilliseconds(200));
        var outcome = await repair.RunAsync(null, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RepairOutcome.InstallFailed, outcome);
        Assert.True(sawCancel);
        Assert.Contains(_log, l => l.Contains("interrotto"));
        Assert.False(Directory.Exists(TempRoot));
    }

    [Fact]
    public void Gate_FreedAfterTimedOutRepair()
    {
        var name = @"Local\BackDropped-test-" + Guid.NewGuid().ToString("N");
        using (RepairGate.Acquire(name)) { }
        using var again = RepairGate.Acquire(name);
        Assert.False(again.Waited);
    }

    [Fact]
    public async Task Run_ReportsPercent()
    {
        var percents = new List<int>();
        await Repair(Serving(Payload), (_, _) => Task.FromResult(0)).RunAsync(null, percents.Add, CancellationToken.None);
        Assert.Equal(100, percents[^1]);
    }

    // ---- una sola istanza ripara ----

    [Fact]
    public void Gate_FirstTakesItAtOnce_SecondWaitsAndKnowsIt()
    {
        var name = @"Local\BackDropped-test-" + Guid.NewGuid().ToString("N");
        using var released = new ManualResetEventSlim();
        var first = RepairGate.Acquire(name);
        Assert.False(first.Waited);

        bool? secondWaited = null;
        var second = new Thread(() =>
        {
            using var gate = RepairGate.Acquire(name);
            secondWaited = gate.Waited;
            Assert.True(released.IsSet);
        });
        second.Start();
        Assert.False(second.Join(300));   // aspetta
        released.Set();
        first.Dispose();
        Assert.True(second.Join(5000));
        Assert.True(secondWaited);

        using var third = RepairGate.Acquire(name);
        Assert.False(third.Waited);
    }

    [Fact]
    public void Gate_Abandoned_CountsAsWaited()
    {
        var name = @"Local\BackDropped-test-" + Guid.NewGuid().ToString("N");
        var owner = new Thread(() => new Mutex(false, name).WaitOne());   // muore senza rilasciarlo
        owner.Start();
        owner.Join();
        using var gate = RepairGate.Acquire(name);
        Assert.True(gate.Waited);
    }

    [Fact]
    public void Gate_DefaultNameIsPerSession()
    {
        Assert.Equal(@"Local\BackDropped.RiparazioneRuntime", RepairGate.DefaultName);
    }
}
