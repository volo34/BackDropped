using Microsoft.Win32;

namespace BackDropped.Core.Tests;

public sealed class NvidiaRequestTests : IDisposable
{
    private readonly string _key = @"Software\BackDropped-test-" + Guid.NewGuid().ToString("N");

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_key, throwOnMissingSubKey: false);

    [Fact]
    public void Take_One_ReturnsTrueOnceAndResetsToZero()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(_key))
            k.SetValue(NvidiaRequest.ValueName, 1, RegistryValueKind.DWord);
        Assert.True(NvidiaRequest.Take(Registry.CurrentUser, _key));
        using (var k = Registry.CurrentUser.OpenSubKey(_key)!)
            Assert.Equal(0, k.GetValue(NvidiaRequest.ValueName));
        Assert.False(NvidiaRequest.Take(Registry.CurrentUser, _key));
    }

    [Fact]
    public void Take_MissingKeyOrValue_False()
    {
        Assert.False(NvidiaRequest.Take(Registry.CurrentUser, _key));
        Registry.CurrentUser.CreateSubKey(_key).Dispose();
        Assert.False(NvidiaRequest.Take(Registry.CurrentUser, _key));
    }

    [Fact]
    public void Take_WrongType_False()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(_key))
            k.SetValue(NvidiaRequest.ValueName, "1");
        Assert.False(NvidiaRequest.Take(Registry.CurrentUser, _key));
    }

    [Fact]
    public void ValueName_AsTheContract()
    {
        Assert.Equal("SupportoNvidiaRichiesto", NvidiaRequest.ValueName);
    }
}

public sealed class UpdateCheckerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rb-upd-" + Guid.NewGuid().ToString("N"));
    private const string Api = "https://api.github.com/repos/esempio/esempio/releases/latest";
    private DateTimeOffset _now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private int _fetches;
    private string _body = Release("v1.2.0");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string Release(string tag, string url = "https://github.com/esempio/esempio/releases/tag/v1.2.0") =>
        $"{{\"tag_name\":\"{tag}\",\"html_url\":\"{url}\",\"draft\":false,\"prerelease\":false}}";

    private UpdateChecker Checker(string api = Api) => new(api, _dir, (_, _) =>
    {
        _fetches++;
        return Task.FromResult(_body);
    }, () => _now);

    [Fact]
    public async Task EmptyUrl_NoNetwork()
    {
        var r = await Checker("").CheckAsync(new Version(1, 0, 0), enabled: true);
        Assert.Equal(UpdateOutcome.Disabled, r.Outcome);
        Assert.Equal(0, _fetches);
    }

    [Fact]
    public async Task SwitchedOff_NoNetwork()
    {
        var r = await Checker().CheckAsync(new Version(1, 0, 0), enabled: false);
        Assert.Equal(UpdateOutcome.Disabled, r.Outcome);
        Assert.Equal(0, _fetches);
    }

    [Fact]
    public async Task NewerVersion_Announced()
    {
        var r = await Checker().CheckAsync(new Version(1, 1, 5), enabled: true);
        Assert.Equal(UpdateOutcome.NewVersion, r.Outcome);
        Assert.Equal(new Version(1, 2, 0), r.Latest!.Version);
        Assert.Equal("https://github.com/esempio/esempio/releases/tag/v1.2.0", r.Latest.Url);
        Assert.Equal("Versione 1.2.0 disponibile", UpdateTexts.Available(r.Latest));
    }

    [Fact]
    public async Task SameOrOlder_UpToDate()
    {
        Assert.Equal(UpdateOutcome.UpToDate, (await Checker().CheckAsync(new Version(1, 2, 0), true)).Outcome);
        _now = _now.AddDays(2);
        Assert.Equal(UpdateOutcome.UpToDate, (await Checker().CheckAsync(new Version(2, 0, 0), true)).Outcome);
    }

    [Fact]
    public async Task AtMostOncePerDay_TheAnswerIsRemembered()
    {
        await Checker().CheckAsync(new Version(1, 0, 0), true);
        _now = _now.AddHours(23);
        var r = await Checker().CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(1, _fetches);
        // Fra un controllo e l'altro l'avviso resta: e' la risposta di prima.
        Assert.Equal(UpdateOutcome.NewVersion, r.Outcome);
        Assert.Equal(new Version(1, 2, 0), r.Latest!.Version);
        // Aggiornata l'app, la stessa risposta non e' piu' una novita'.
        Assert.Equal(UpdateOutcome.UpToDate, (await Checker().CheckAsync(new Version(1, 2, 0), true)).Outcome);

        _now = _now.AddHours(2);
        await Checker().CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(2, _fetches);
    }

    [Fact]
    public async Task Failure_NoNotice_RetryAfterAnHour()
    {
        var failing = new UpdateChecker(Api, _dir, (_, _) => { _fetches++; throw new HttpRequestException("rete"); }, () => _now);
        var r = await failing.CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(UpdateOutcome.Failed, r.Outcome);
        _now = _now.AddMinutes(30);
        await failing.CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(1, _fetches);
        _now = _now.AddMinutes(31);
        await failing.CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(2, _fetches);
    }

    [Fact]
    public async Task NotFound404_RepoNotPublicOrNoRelease_NoNoticeNoErrorAndAskedOncePerDay()
    {
        var notFound = new UpdateChecker(Api, _dir, (_, _) =>
        {
            _fetches++;
            throw new HttpRequestException("Response status code does not indicate success: 404 (Not Found).", null, System.Net.HttpStatusCode.NotFound);
        }, () => _now);
        var r = await notFound.CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(UpdateOutcome.UpToDate, r.Outcome);
        Assert.Null(r.Latest);
        // Non e' un guasto: si richiede dopo un giorno, non dopo un'ora.
        _now = _now.AddHours(2);
        Assert.Equal(UpdateOutcome.UpToDate, (await notFound.CheckAsync(new Version(1, 0, 0), true)).Outcome);
        Assert.Equal(1, _fetches);
        _now = _now.AddHours(23);
        await notFound.CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(2, _fetches);
    }

    [Fact]
    public async Task ServerError500_StillFailed()
    {
        var failing = new UpdateChecker(Api, _dir, (_, _) => throw new HttpRequestException("500", null, System.Net.HttpStatusCode.InternalServerError), () => _now);
        Assert.Equal(UpdateOutcome.Failed, (await failing.CheckAsync(new Version(1, 0, 0), true)).Outcome);
    }

    [Theory]
    [InlineData("{\"tag_name\":\"versione-nuova\"}")]
    [InlineData("non json")]
    [InlineData("{\"tag_name\":\"v1.3.0\",\"draft\":true}")]
    [InlineData("{\"tag_name\":\"v1.3.0\",\"prerelease\":true}")]
    public async Task BadOrUnpublishedRelease_Failed(string body)
    {
        _body = body;
        var r = await Checker().CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(UpdateOutcome.Failed, r.Outcome);
    }

    // Stato ricordato in ultima-versione.json, scritto a mano o rotto: mai un'eccezione, mai un link non https.
    private void WriteState(string json)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "ultima-versione.json"), json);
    }

    [Theory]
    [InlineData("\"javascript:alert(1)\"")]
    [InlineData("\"http://github.com/esempio/esempio/releases\"")]
    [InlineData("\"/releases/tag/v1.3.0\"")]
    [InlineData("\"non è un indirizzo\"")]
    [InlineData("\"\"")]
    [InlineData("5")]
    public async Task RememberedState_PageNotHttps_NoLink(string page)
    {
        WriteState($"{{\"controllato\":\"{_now:o}\",\"fallito\":false,\"versione\":\"1.3.0\",\"pagina\":{page}}}");
        var r = await Checker().CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(0, _fetches);
        Assert.Equal(UpdateOutcome.NewVersion, r.Outcome);
        Assert.Null(r.Latest!.Url);
    }

    [Fact]
    public async Task RememberedState_HttpsPage_Kept()
    {
        WriteState($"{{\"controllato\":\"{_now:o}\",\"fallito\":false,\"versione\":\"1.3.0\",\"pagina\":\"https://github.com/esempio/esempio/releases/tag/v1.3.0\"}}");
        var r = await Checker().CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal("https://github.com/esempio/esempio/releases/tag/v1.3.0", r.Latest!.Url);
    }

    [Theory]
    [InlineData("non json")]
    [InlineData("[]")]
    [InlineData("{\"controllato\":5,\"fallito\":false}")]
    [InlineData("{\"controllato\":\"ieri\",\"fallito\":false}")]
    [InlineData("{\"fallito\":\"no\"}")]
    public async Task RememberedState_Corrupt_AsksAgainWithoutErrors(string json)
    {
        WriteState(json);
        var r = await Checker().CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(1, _fetches);
        Assert.Equal(UpdateOutcome.NewVersion, r.Outcome);
    }

    [Fact]
    public async Task NonHttpsPage_NotShownAsLink()
    {
        _body = Release("v1.3.0", "javascript:alert(1)");
        var r = await Checker().CheckAsync(new Version(1, 0, 0), true);
        Assert.Equal(UpdateOutcome.NewVersion, r.Outcome);
        Assert.Null(r.Latest!.Url);
    }

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("v2.0.0-rc1", null)]
    [InlineData("", null)]
    public void ParseTag(string tag, string? expected)
    {
        Assert.Equal(expected, UpdateChecker.ParseTag(tag)?.ToString(3));
    }

    [Theory]
    [InlineData("1.2.3+abcdef0", "1.2.3")]
    [InlineData("0.1.0", "0.1.0")]
    [InlineData(null, "0.0.0")]
    public void AppVersion_FromInformationalVersion(string? informational, string expected)
    {
        Assert.Equal(expected, AppVersion.Parse(informational).ToString(3));
    }
}

public sealed class DataCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rb-clean-" + Guid.NewGuid().ToString("N"));
    private string Data => Path.Combine(_root, "BackDropped");
    private string Hub => Path.Combine(_root, "hub");
    private const string Rev = "0123456789abcdef0123456789abcdef01234567";
    private const string OtherRev = "fedcba9876543210fedcba9876543210fedcba98";
    private string Repo => Path.Combine(Hub, "models--ZhengPeng7--BiRefNet_lite");

    public DataCleanupTests()
    {
        Directory.CreateDirectory(Path.Combine(Data, "logs"));
        File.WriteAllText(Path.Combine(Data, "impostazioni.json"), "{}");
        File.WriteAllText(Path.Combine(Data, "logs", "app.log"), "x");
        Directory.CreateDirectory(Path.Combine(Hub, "models--ZhengPeng7--BiRefNet_lite", "snapshots"));
        Directory.CreateDirectory(Path.Combine(Hub, "models--altro--modello"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void WithoutModels_OnlyTheDataFolder()
    {
        var result = DataCleanup.Run(Data, _root, null, []);
        Assert.True(result.Complete);
        Assert.False(Directory.Exists(Data));
        Assert.True(Directory.Exists(Path.Combine(Hub, "models--ZhengPeng7--BiRefNet_lite")));
    }

    [Fact]
    public void WithModels_OnlyTheCatalogRepos()
    {
        var result = DataCleanup.Run(Data, _root, Hub, [("ZhengPeng7/BiRefNet_lite", Rev), ("ZhengPeng7/BiRefNet-matting", Rev)]);
        Assert.True(result.Complete);
        Assert.False(Directory.Exists(Path.Combine(Hub, "models--ZhengPeng7--BiRefNet_lite")));
        // Un modello che non e' del catalogo (di un altro programma) resta.
        Assert.True(Directory.Exists(Path.Combine(Hub, "models--altro--modello")));
    }

    // Snapshot senza symlink (Windows senza modalita' sviluppatore): file veri, nessun blob.
    private void CopySnapshot(string revision, string content)
    {
        var dir = Path.Combine(Repo, "snapshots", revision);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "model.safetensors"), content);
    }

    [Fact]
    public void WithModels_OtherRevisionOfTheSameRepo_Stays()
    {
        // Cache condivisa: un altro programma usa un'altra revisione dello stesso repository.
        CopySnapshot(Rev, "nostro");
        CopySnapshot(OtherRev, "altrui");
        Directory.CreateDirectory(Path.Combine(Repo, "refs"));
        File.WriteAllText(Path.Combine(Repo, "refs", "main"), Rev);
        File.WriteAllText(Path.Combine(Repo, "refs", "dev"), OtherRev);
        Directory.CreateDirectory(Path.Combine(Hub, ".locks", "models--ZhengPeng7--BiRefNet_lite"));

        var result = DataCleanup.Run(Data, _root, Hub, [("ZhengPeng7/BiRefNet_lite", Rev)]);

        Assert.True(result.Complete);
        Assert.False(Directory.Exists(Path.Combine(Repo, "snapshots", Rev)));
        Assert.False(File.Exists(Path.Combine(Repo, "refs", "main")));
        Assert.Equal("altrui", File.ReadAllText(Path.Combine(Repo, "snapshots", OtherRev, "model.safetensors")));
        Assert.True(File.Exists(Path.Combine(Repo, "refs", "dev")));
        Assert.True(Directory.Exists(Path.Combine(Hub, ".locks", "models--ZhengPeng7--BiRefNet_lite")));
    }

    [Fact]
    public void WithModels_LastRevision_RemovesTheRepoFolder()
    {
        CopySnapshot(Rev, "nostro");
        Directory.CreateDirectory(Path.Combine(Repo, "blobs"));
        File.WriteAllText(Path.Combine(Repo, "blobs", "abc.incomplete"), "pezzo");
        Directory.CreateDirectory(Path.Combine(Hub, ".locks", "models--ZhengPeng7--BiRefNet_lite"));

        Assert.True(DataCleanup.Run(Data, _root, Hub, [("ZhengPeng7/BiRefNet_lite", Rev)]).Complete);

        Assert.False(Directory.Exists(Repo));
        Assert.False(Directory.Exists(Path.Combine(Hub, ".locks", "models--ZhengPeng7--BiRefNet_lite")));
    }

    [Fact]
    public void WithModels_SharedBlobs_OnlyOursRemoved()
    {
        // Con i symlink (modalita' sviluppatore o amministratore): le snapshot puntano ai blob.
        var blobs = Path.Combine(Repo, "blobs");
        Directory.CreateDirectory(blobs);
        File.WriteAllText(Path.Combine(blobs, "solo-nostro"), "a");
        File.WriteAllText(Path.Combine(blobs, "condiviso"), "b");
        File.WriteAllText(Path.Combine(blobs, "solo-altrui"), "c");
        var ours = Path.Combine(Repo, "snapshots", Rev);
        var theirs = Path.Combine(Repo, "snapshots", OtherRev);
        Directory.CreateDirectory(ours);
        Directory.CreateDirectory(theirs);
        try
        {
            File.CreateSymbolicLink(Path.Combine(ours, "model.safetensors"), @"..\..\blobs\solo-nostro");
        }
        catch (IOException) { return; }          // symlink non permessi su questa macchina: c'e' il caso con le copie
        catch (UnauthorizedAccessException) { return; }
        File.CreateSymbolicLink(Path.Combine(ours, "config.json"), @"..\..\blobs\condiviso");
        File.CreateSymbolicLink(Path.Combine(theirs, "config.json"), @"..\..\blobs\condiviso");
        File.CreateSymbolicLink(Path.Combine(theirs, "model.safetensors"), @"..\..\blobs\solo-altrui");

        Assert.True(DataCleanup.Run(Data, _root, Hub, [("ZhengPeng7/BiRefNet_lite", Rev)]).Complete);

        Assert.False(Directory.Exists(ours));
        Assert.False(File.Exists(Path.Combine(blobs, "solo-nostro")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(blobs, "condiviso")));
        Assert.Equal("c", File.ReadAllText(Path.Combine(theirs, "model.safetensors")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithModels_OtherSnapshotNotFullyReadable_NoBlobRemoved(bool snapshotIsAJunction)
    {
        // Un'altra snapshot che e' un collegamento (o ne contiene uno) potrebbe usare qualunque blob:
        // si toglie solo la snapshot nostra, i blob restano tutti.
        var blobs = Path.Combine(Repo, "blobs");
        Directory.CreateDirectory(blobs);
        File.WriteAllText(Path.Combine(blobs, "solo-nostro"), "a");
        var ours = Path.Combine(Repo, "snapshots", Rev);
        var theirs = Path.Combine(Repo, "snapshots", OtherRev);
        Directory.CreateDirectory(ours);
        try
        {
            File.CreateSymbolicLink(Path.Combine(ours, "model.safetensors"), @"..\..\blobs\solo-nostro");
        }
        catch (IOException) { return; }          // symlink non permessi su questa macchina
        catch (UnauthorizedAccessException) { return; }
        var elsewhere = Path.Combine(_root, "altrove-snapshot");
        Directory.CreateDirectory(elsewhere);
        var link = snapshotIsAJunction ? theirs : Path.Combine(theirs, "sotto");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        TestJunction.Create(link, elsewhere);

        Assert.True(DataCleanup.Run(Data, _root, Hub, [("ZhengPeng7/BiRefNet_lite", Rev)]).Complete);

        Assert.False(Directory.Exists(ours));
        Assert.Equal("a", File.ReadAllText(Path.Combine(blobs, "solo-nostro")));
        Assert.True(Directory.Exists(theirs));
        Directory.Delete(link);   // solo il collegamento, prima della pulizia del test
    }

    [Fact]
    public void WithModels_OnlyRevisionsFromTheRegistry_Removed()
    {
        // Come --disinstalla-dati --con-modelli: la lista viene solo dal registro. Il catalogo attuale usa
        // Rev, ma era gia' nella cache di un altro programma (non nel registro): resta. Un catalogo
        // precedente usava OtherRev, scaricata dall'app e annotata nel registro: se ne va. Una terza
        // revisione non scaricata da noi resta.
        const string Foreign = "1111111111111111111111111111111111111111";
        CopySnapshot(Rev, "attuale");
        CopySnapshot(OtherRev, "vecchia");
        CopySnapshot(Foreign, "altrui");
        var registry = DownloadedModels.PathIn(Data);
        DownloadedModels.Add(registry, "ZhengPeng7/BiRefNet_lite", OtherRev);

        Assert.True(DataCleanup.Run(Data, _root, Hub, DownloadedModels.Load(registry)).Complete);

        Assert.Equal("attuale", File.ReadAllText(Path.Combine(Repo, "snapshots", Rev, "model.safetensors")));
        Assert.False(Directory.Exists(Path.Combine(Repo, "snapshots", OtherRev)));
        Assert.Equal("altrui", File.ReadAllText(Path.Combine(Repo, "snapshots", Foreign, "model.safetensors")));
        Assert.False(Directory.Exists(Data));
    }

    [Fact]
    public void WithModels_NoRegistryFile_NoModelRemoved()
    {
        // Installazione senza registro: meglio lasciare file che cancellare quelli di altri.
        CopySnapshot(Rev, "attuale");
        var registry = DownloadedModels.PathIn(Data);
        Assert.False(File.Exists(registry));

        Assert.True(DataCleanup.Run(Data, _root, Hub, DownloadedModels.Load(registry)).Complete);

        Assert.Equal("attuale", File.ReadAllText(Path.Combine(Repo, "snapshots", Rev, "model.safetensors")));
        Assert.False(Directory.Exists(Data));
    }

    [Fact]
    public void Registry_AddLoadRemove_NoDuplicates_CorruptFileIsEmpty()
    {
        var registry = Path.Combine(_root, "reg", DownloadedModels.FileName);
        Assert.Empty(DownloadedModels.Load(registry));
        DownloadedModels.Add(registry, "a/b", Rev);
        DownloadedModels.Add(registry, "a/b", Rev);
        DownloadedModels.Add(registry, "a/b", OtherRev);
        Assert.Equal([("a/b", Rev), ("a/b", OtherRev)], DownloadedModels.Load(registry));
        DownloadedModels.Remove(registry, "a/b", Rev);
        Assert.Equal([("a/b", OtherRev)], DownloadedModels.Load(registry));
        File.WriteAllText(registry, "{ non e' json");
        Assert.Empty(DownloadedModels.Load(registry));
        DownloadedModels.Add(registry, "c/d", Rev);   // un file rotto si riscrive
        Assert.Equal([("c/d", Rev)], DownloadedModels.Load(registry));
    }

    [Fact]
    public void WithModels_RepoFolderIsAJunction_NotFollowed()
    {
        var elsewhere = Path.Combine(_root, "altrove-repo");
        Directory.CreateDirectory(Path.Combine(elsewhere, "snapshots", Rev));
        File.WriteAllText(Path.Combine(elsewhere, "snapshots", Rev, "model.safetensors"), "resta");
        Directory.Delete(Repo, true);
        TestJunction.Create(Repo, elsewhere);

        DataCleanup.Run(Data, _root, Hub, [("ZhengPeng7/BiRefNet_lite", Rev)]);

        Assert.Equal("resta", File.ReadAllText(Path.Combine(elsewhere, "snapshots", Rev, "model.safetensors")));
        Directory.Delete(Repo);   // solo il collegamento, prima della pulizia del test
    }

    [Fact]
    public void MalformedRepo_NeverLeavesTheCache()
    {
        DataCleanup.Run(Data, _root, Hub, [("../../fuori", Rev), ("a/b/c", Rev), ("", Rev), ("altro/modello", @"..\.."), ("altro/modello", "")]);
        Assert.True(Directory.Exists(Hub));
        Assert.True(Directory.Exists(Path.Combine(Hub, "models--altro--modello")));
    }

    [Fact]
    public void LockedFile_NotComplete_RestRemoved()
    {
        var locked = Path.Combine(Data, "logs", "app.log");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = DataCleanup.Run(Data, _root, null, []);
            Assert.False(result.Complete);
            Assert.Contains(locked, result.Remaining);
            Assert.False(File.Exists(Path.Combine(Data, "impostazioni.json")));
        }
    }

    [Fact]
    public void MissingFolders_Complete()
    {
        Directory.Delete(_root, true);
        Assert.True(DataCleanup.Run(Data, _root, Hub, [("ZhengPeng7/BiRefNet_lite", Rev)]).Complete);
    }

    [Fact]
    public void JunctionInsideTheDataFolder_RemovedAsALink_TargetUntouched()
    {
        var target = Path.Combine(_root, "bersaglio");
        Directory.CreateDirectory(Path.Combine(target, "sotto"));
        File.WriteAllText(Path.Combine(target, "file.txt"), "resta");
        File.WriteAllText(Path.Combine(target, "sotto", "altro.txt"), "resta");
        TestJunction.Create(Path.Combine(Data, "logs", "collegamento"), target);

        Assert.True(DataCleanup.Run(Data, _root, null, []).Complete);

        Assert.False(Directory.Exists(Data));
        Assert.Equal("resta", File.ReadAllText(Path.Combine(target, "file.txt")));
        Assert.Equal("resta", File.ReadAllText(Path.Combine(target, "sotto", "altro.txt")));
    }

    [Theory]
    [InlineData("BackDropped")]                 // relativo: GetFolderPath ha restituito «»
    [InlineData(@"BackDropped\..\BackDropped")]
    public void RelativeDataFolder_TouchesNothing(string relative)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => DataCleanup.Run(relative, _root, Hub, [("ZhengPeng7/BiRefNet_lite", Rev)]));
        Assert.StartsWith("niente cancellato", ex.Message);
        Assert.True(Directory.Exists(Path.Combine(Hub, "models--ZhengPeng7--BiRefNet_lite")));
        Assert.True(File.Exists(Path.Combine(Data, "impostazioni.json")));
    }

    [Fact]
    public void FolderNotNamedLikeTheApp_TouchesNothing()
    {
        var other = Path.Combine(_root, "Altro");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "a.txt"), "resta");
        Assert.Throws<InvalidOperationException>(() => DataCleanup.Run(other, _root, Hub, [("ZhengPeng7/BiRefNet_lite", Rev)]));
        Assert.True(File.Exists(Path.Combine(other, "a.txt")));
        Assert.True(Directory.Exists(Path.Combine(Hub, "models--ZhengPeng7--BiRefNet_lite")));
    }

    [Fact]
    public void DataFolderNotDirectlyUnderLocalAppData_TouchesNothing()
    {
        // Si chiama BackDropped, ma sta un livello piu' in basso (o la cartella di sistema e' vuota).
        Assert.Throws<InvalidOperationException>(() => DataCleanup.Run(Data, Path.Combine(_root, "altrove"), null, []));
        Assert.Throws<InvalidOperationException>(() => DataCleanup.Run(Data, "", null, []));
        Assert.True(File.Exists(Path.Combine(Data, "impostazioni.json")));
    }

    [Fact]
    public void CheckDataDirectory_AcceptsTrailingSeparatorAndCase()
    {
        Assert.Null(DataCleanup.CheckDataDirectory(Data + @"\", _root + @"\"));
        Assert.Null(DataCleanup.CheckDataDirectory(Path.Combine(_root, "backdropped"), _root));
    }

    [Fact]
    public void HubCache_FromEnvironmentLikeHuggingFace()
    {
        Assert.Equal(@"X:\c", DataCleanup.HubCache(v => v == "HF_HUB_CACHE" ? @"X:\c" : null, @"C:\Users\u"));
        Assert.Equal(@"X:\h\hub", DataCleanup.HubCache(v => v == "HF_HOME" ? @"X:\h" : null, @"C:\Users\u"));
        Assert.Equal(@"C:\Users\u\.cache\huggingface\hub", DataCleanup.HubCache(_ => null, @"C:\Users\u"));
    }

    [Fact]
    public void CommandLine_Options()
    {
        Assert.True(DataCleanup.IsCommand(["--disinstalla-dati"]));
        Assert.True(DataCleanup.IsCommand(["--disinstalla-dati", "--con-modelli"]));
        Assert.False(DataCleanup.IsCommand(["--disinstalla-dati", "foto.jpg"]));
        Assert.False(DataCleanup.IsCommand(["foto.jpg"]));
        Assert.True(DataCleanup.WithModels(["--disinstalla-dati", "--con-modelli"]));
        Assert.False(DataCleanup.WithModels(["--disinstalla-dati"]));
    }
}
