using System.Text;

namespace BackDropped.Core.Tests;

public sealed class CatalogUpdaterTests : IDisposable
{
    private static readonly (string Private, string Public) Keys = CatalogSignature.GenerateKeys();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rb-upd-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    public CatalogUpdaterTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "app", "removebg"));
        Directory.CreateDirectory(Path.Combine(_dir, "web"));
        File.WriteAllText(Included, TestCatalog.Json("2026-12-01", number: 1));
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private string Included => Path.Combine(_dir, "app", "removebg", "catalogo.json");
    private string Store => Path.Combine(_dir, "locale");
    private string Online => Path.Combine(_dir, "web", "catalogo.json");
    private string OnlineUrl => new Uri(Online).AbsoluteUri;

    private CatalogStore NewStore() => new(Included, Store, Keys.Public);
    private CatalogUpdater Updater(Func<Uri, CancellationToken, Task<byte[]>>? fetch = null, bool allowFile = true) =>
        new(NewStore(), fetch ?? CatalogUpdater.DefaultFetchAsync, () => _now, allowFile);

    private void Publish(string json, string? signWith = null, string? signature = null)
    {
        var bytes = new UTF8Encoding(false).GetBytes(json);
        File.WriteAllBytes(Online, bytes);
        File.WriteAllText(Online + ".sig", signature ?? CatalogSignature.Sign(bytes, signWith ?? Keys.Private));
    }

    private bool Adopted() => NewStore().Load().Downloaded;

    [Fact]
    public async Task EmptyUrl_NoNetwork()
    {
        var called = false;
        var r = await Updater((_, _) => { called = true; return Task.FromResult(Array.Empty<byte>()); }).CheckAsync("", force: true);
        Assert.Equal(CatalogUpdateOutcome.Disabled, r.Outcome);
        Assert.False(called);
        Assert.False(Directory.Exists(Store));
    }

    [Fact]
    public async Task SignedAndNewer_IsAdopted_AndSavedWithItsSignature()
    {
        Publish(TestCatalog.Json("2026-12-08", number: 2));
        var r = await Updater().CheckAsync(OnlineUrl, force: false);
        Assert.Equal(CatalogUpdateOutcome.Adopted, r.Outcome);
        var store = NewStore();
        Assert.Equal(File.ReadAllBytes(Online), File.ReadAllBytes(store.DownloadedPath!));
        Assert.True(File.Exists(store.DownloadedPath + ".sig"));
        var sel = store.Load();
        Assert.True(sel.Downloaded);
        Assert.Equal(2, sel.Catalog.Number);
    }

    [Fact]
    public async Task WrongSignature_IsRejected_PreviousCatalogStays()
    {
        Publish(TestCatalog.Json("2026-12-08", number: 2), signWith: CatalogSignature.GenerateKeys().PrivatePem);
        var r = await Updater().CheckAsync(OnlineUrl, force: false);
        Assert.Equal(CatalogUpdateOutcome.Rejected, r.Outcome);
        Assert.Contains("firma", r.Message);
        Assert.False(Adopted());
    }

    [Fact]
    public async Task ValidSignatureOfOtherBytes_IsRejected()
    {
        // La firma di un catalogo buono messa accanto a un catalogo cambiato.
        var good = new UTF8Encoding(false).GetBytes(TestCatalog.Json("2026-12-08", number: 2));
        Publish(TestCatalog.Json("2026-12-08", number: 2).Replace("ZhengPeng7/BiRefNet_lite", "Attacker/x"),
            signature: CatalogSignature.Sign(good, Keys.Private));
        Assert.Equal(CatalogUpdateOutcome.Rejected, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
    }

    [Fact]
    public async Task SignatureOfTheCrlfCopy_DoesNotVerifyTheLfFile()
    {
        // I1: firmare la copia di lavoro con CRLF e servire il blob con LF = rifiuto (per questo -text).
        var lf = TestCatalog.Json("2026-12-08", number: 2).Replace("\r\n", "\n");
        var crlf = Encoding.UTF8.GetBytes(lf.Replace("\n", "\r\n"));
        Publish(lf, signature: CatalogSignature.Sign(crlf, Keys.Private));
        Assert.Equal(CatalogUpdateOutcome.Rejected, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
    }

    [Fact]
    public async Task MissingSignatureFile_IsAFailure_NothingAdopted()
    {
        Publish(TestCatalog.Json("2026-12-08", number: 2));
        File.Delete(Online + ".sig");
        Assert.Equal(CatalogUpdateOutcome.Failed, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
        Assert.False(Adopted());
    }

    [Theory]
    [InlineData("{ rotto")]
    [InlineData("{\"versione_schema\":2,\"numero\":9,\"aggiornato\":\"2026-12-08\",\"modelli\":[]}")]
    public async Task SignedButUnreadableOrUnsupportedSchema_IsRejected(string json)
    {
        Publish(json);
        Assert.Equal(CatalogUpdateOutcome.Rejected, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
        Assert.False(Adopted());
    }

    [Fact]
    public async Task SignedButWithoutAPresetDefault_IsRejected()
    {
        Publish(TestCatalog.Json("2026-12-08", number: 2).Replace("\"chiave\": \"birefnet_lite\"", "\"chiave\": \"altro\""));
        var r = await Updater().CheckAsync(OnlineUrl, force: false);
        Assert.Equal(CatalogUpdateOutcome.Rejected, r.Outcome);
        Assert.Contains("birefnet_lite", r.Message);
    }

    [Fact]
    public async Task SignedButNotAHigherNumber_IsNotAdopted_EvenWithALaterDate()
    {
        Publish(TestCatalog.Json("2026-12-09", number: 1));
        var r = await Updater().CheckAsync(OnlineUrl, force: false);
        Assert.Equal(CatalogUpdateOutcome.UpToDate, r.Outcome);
        Assert.False(Adopted());
    }

    [Fact]
    public async Task Replay_SameDateDifferentBytes_LowerNumber_IsNotAdopted()
    {
        // I2: A (numero 2) poi B (numero 3) lo stesso giorno; chi serve di nuovo A non torna indietro.
        var a = TestCatalog.Json("2026-12-08", number: 2);
        var b = TestCatalog.Json("2026-12-08", number: 3).Replace(TestCatalog.Rev1, TestCatalog.Rev4);
        Publish(a);
        Assert.Equal(CatalogUpdateOutcome.Adopted, (await Updater().CheckAsync(OnlineUrl, force: true)).Outcome);
        Publish(b);
        Assert.Equal(CatalogUpdateOutcome.Adopted, (await Updater().CheckAsync(OnlineUrl, force: true)).Outcome);
        Publish(a);
        Assert.Equal(CatalogUpdateOutcome.UpToDate, (await Updater().CheckAsync(OnlineUrl, force: true)).Outcome);
        Assert.Equal(TestCatalog.Rev4, NewStore().Load().Catalog.Find("birefnet_hr_matting")!.Revision);
    }

    [Fact]
    public async Task FutureDate_IsRejected()
    {
        Publish(TestCatalog.Json("2207-01-01", number: 2));
        var r = await Updater().CheckAsync(OnlineUrl, force: false);
        Assert.Equal(CatalogUpdateOutcome.Rejected, r.Outcome);
        Assert.Contains("futuro", r.Message);
        // Due giorni avanti (fusi orari, orologi sfasati) vanno ancora bene.
        Publish(TestCatalog.Json("2026-12-12", number: 2));
        Assert.Equal(CatalogUpdateOutcome.Adopted, (await Updater().CheckAsync(OnlineUrl, force: true)).Outcome);
    }

    [Fact]
    public async Task SameCatalogAgain_IsUpToDate()
    {
        Publish(TestCatalog.Json("2026-12-08", number: 2));
        Assert.Equal(CatalogUpdateOutcome.Adopted, (await Updater().CheckAsync(OnlineUrl, force: true)).Outcome);
        Assert.Equal(CatalogUpdateOutcome.UpToDate, (await Updater().CheckAsync(OnlineUrl, force: true)).Outcome);
    }

    [Fact]
    public async Task LastCheckInTheFuture_ChecksAgain()
    {
        // Orologio tornato indietro (o un controllo registrato con un'ora sbagliata): non si resta fermi per sempre.
        Publish(TestCatalog.Json("2026-11-01", number: 1));
        Assert.Equal(CatalogUpdateOutcome.UpToDate, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
        _now = _now.AddHours(-3);
        Assert.Equal(CatalogUpdateOutcome.UpToDate, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
    }

    [Fact]
    public async Task AfterASuccess_AtMostOncePerDay_UnlessForced()
    {
        Publish(TestCatalog.Json("2026-11-01", number: 1));
        Assert.Equal(CatalogUpdateOutcome.UpToDate, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
        Publish(TestCatalog.Json("2026-12-08", number: 2));
        _now = _now.AddHours(5);
        Assert.Equal(CatalogUpdateOutcome.NotDue, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
        Assert.Equal(CatalogUpdateOutcome.Adopted, (await Updater().CheckAsync(OnlineUrl, force: true)).Outcome);
        Publish(TestCatalog.Json("2026-12-09", number: 3));
        _now = _now.AddHours(25);
        Assert.Equal(CatalogUpdateOutcome.Adopted, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
    }

    [Fact]
    public async Task AfterAFailure_RetriesAfterAnHour_NotAfterADay()
    {
        // Senza rete non si riprova a ogni avvio, ma nemmeno si aspetta un giorno intero.
        Assert.Equal(CatalogUpdateOutcome.Failed, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
        Publish(TestCatalog.Json("2026-12-08", number: 2));
        _now = _now.AddMinutes(30);
        Assert.Equal(CatalogUpdateOutcome.NotDue, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
        _now = _now.AddMinutes(31);
        Assert.Equal(CatalogUpdateOutcome.Adopted, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
    }

    [Fact]
    public async Task RejectedSignature_AlsoRetriesAfterAnHour()
    {
        // Durante la propagazione della CDN catalogo nuovo e firma vecchia possono arrivare insieme.
        var good = new UTF8Encoding(false).GetBytes(TestCatalog.Json("2026-12-07", number: 2));
        Publish(TestCatalog.Json("2026-12-08", number: 3), signature: CatalogSignature.Sign(good, Keys.Private));
        Assert.Equal(CatalogUpdateOutcome.Rejected, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
        Publish(TestCatalog.Json("2026-12-08", number: 3));
        _now = _now.AddMinutes(61);
        Assert.Equal(CatalogUpdateOutcome.Adopted, (await Updater().CheckAsync(OnlineUrl, force: false)).Outcome);
    }

    [Fact]
    public async Task NetworkError_IsAFailure_NeverThrows()
    {
        var r = await Updater((_, _) => throw new HttpRequestException("rete assente")).CheckAsync("https://example.com/c.json", force: true);
        Assert.Equal(CatalogUpdateOutcome.Failed, r.Outcome);
        Assert.Contains("rete assente", r.Message);
    }

    [Fact]
    public async Task Https_FetchesTheCatalogAndTheSigNextToIt()
    {
        var bytes = new UTF8Encoding(false).GetBytes(TestCatalog.Json("2026-12-08", number: 2));
        var sig = Encoding.ASCII.GetBytes(CatalogSignature.Sign(bytes, Keys.Private));
        var asked = new List<string>();
        var r = await Updater((u, _) =>
        {
            asked.Add(u.AbsoluteUri);
            return Task.FromResult(u.AbsolutePath.EndsWith(".sig") ? sig : bytes);
        }, allowFile: false).CheckAsync("https://example.com/removebg/catalogo.json?raw=true", force: true);
        Assert.Equal(CatalogUpdateOutcome.Adopted, r.Outcome);
        // La firma e' sul percorso, non attaccata alla query.
        Assert.Equal(["https://example.com/removebg/catalogo.json?raw=true", "https://example.com/removebg/catalogo.json.sig?raw=true"], asked);
    }

    [Theory]
    [InlineData("http://example.com/c.json")]
    [InlineData("ftp://example.com/c.json")]
    [InlineData("file://server/share/c.json")]
    public async Task UnsupportedScheme_IsNeverFetched(string url)
    {
        var called = false;
        var r = await Updater((_, _) => { called = true; return Task.FromResult(Array.Empty<byte>()); }).CheckAsync(url, force: true);
        Assert.Equal(CatalogUpdateOutcome.Failed, r.Outcome);
        Assert.False(called);
    }

    [Fact]
    public async Task FileUrl_WithoutTheTestSwitch_IsNeverFetched()
    {
        Publish(TestCatalog.Json("2026-12-08", number: 2));
        var r = await Updater(allowFile: false).CheckAsync(OnlineUrl, force: true);
        Assert.Equal(CatalogUpdateOutcome.Failed, r.Outcome);
        Assert.Contains(CatalogUpdater.FileUrlSwitch, r.Message);
        Assert.False(Adopted());
    }

    [Fact]
    public async Task ConcurrentChecks_AreSerialized_AndAdoptOnce()
    {
        Publish(TestCatalog.Json("2026-12-08", number: 2));
        var inside = 0;
        var max = 0;
        async Task<byte[]> SlowFetch(Uri u, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref inside);
            int seen;
            while (n > (seen = Volatile.Read(ref max)) && Interlocked.CompareExchange(ref max, n, seen) != seen) { }
            await Task.Delay(50, ct);
            Interlocked.Decrement(ref inside);
            return await CatalogUpdater.DefaultFetchAsync(u, ct);
        }
        var results = await Task.WhenAll(Updater(SlowFetch).CheckAsync(OnlineUrl, true), Updater(SlowFetch).CheckAsync(OnlineUrl, true));
        Assert.Equal(1, max);
        Assert.Single(results, r => r.Outcome == CatalogUpdateOutcome.Adopted);
        Assert.Single(results, r => r.Outcome == CatalogUpdateOutcome.UpToDate);
    }

    [Fact]
    public async Task TooLargeFile_IsAFailure()
    {
        File.WriteAllBytes(Online, new byte[CatalogUpdater.MaxBytes + 1]);
        File.WriteAllText(Online + ".sig", "x");
        Assert.Equal(CatalogUpdateOutcome.Failed, (await Updater().CheckAsync(OnlineUrl, force: true)).Outcome);
    }
}
