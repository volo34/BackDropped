using System.Text;

namespace BackDropped.Core.Tests;

public sealed class CatalogStoreTests : IDisposable
{
    private static readonly (string Private, string Public) Keys = CatalogSignature.GenerateKeys();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rb-cat-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = [];

    public CatalogStoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private string Included => Path.Combine(_dir, "app", "removebg", "catalogo.json");
    private string Downloaded => Path.Combine(_dir, "scaricato");

    private CatalogStore Store() => new(Included, Downloaded, Keys.Public);

    private void WriteIncluded(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Included)!);
        File.WriteAllText(Included, json);
    }

    private string WriteDownloaded(string json, string? privateKey = null)
    {
        var bytes = new UTF8Encoding(false).GetBytes(json);
        var sig = Encoding.ASCII.GetBytes(CatalogSignature.Sign(bytes, privateKey ?? Keys.Private));
        var store = Store();
        store.Adopt(bytes, sig, Catalog.Parse(json).Number);
        return store.DownloadedPath!;
    }

    [Fact]
    public void OnlyIncluded_IsUsed_AndNotPassedToTheBatchEngine()
    {
        WriteIncluded(TestCatalog.Json());
        var sel = Store().Load(_log.Add);
        Assert.Equal(4, sel.Catalog.Models.Count);
        Assert.Equal(Included, sel.Path);
        Assert.False(sel.Downloaded);
        Assert.Null(sel.PathForBatches);
    }

    [Fact]
    public void NothingAtAll_IsTheEmptyCatalog_WithALogLine()
    {
        var sel = Store().Load(_log.Add);
        Assert.Empty(sel.Catalog.Models);
        Assert.Null(sel.Path);
        Assert.NotEmpty(_log);
    }

    [Fact]
    public void SignedDownloaded_WithAHigherNumber_WinsAndGoesToTheEngine()
    {
        WriteIncluded(TestCatalog.Json(number: 1));
        var path = WriteDownloaded(TestCatalog.Json("2026-12-05", number: 2));
        var sel = Store().Load(_log.Add);
        Assert.True(sel.Downloaded);
        Assert.Equal(2, sel.Catalog.Number);
        Assert.Equal(path, sel.PathForBatches);
    }

    [Fact]
    public void Downloaded_WithTheSameNumberAsIncluded_IsIgnored()
    {
        // A parita' di numero vale il catalogo che viaggia con l'app.
        WriteIncluded(TestCatalog.Json(number: 3));
        WriteDownloaded(TestCatalog.Json("2026-12-05", number: 3));
        Assert.False(Store().Load(_log.Add).Downloaded);
    }

    [Fact]
    public void Downloaded_OlderThanIncluded_IsIgnored()
    {
        // Un'app aggiornata porta un catalogo piu' recente di quello scaricato tempo fa.
        WriteIncluded(TestCatalog.Json("2027-01-10", number: 5));
        WriteDownloaded(TestCatalog.Json("2026-12-05", number: 2));
        var sel = Store().Load(_log.Add);
        Assert.False(sel.Downloaded);
        Assert.Equal(5, sel.Catalog.Number);
    }

    [Fact]
    public void Downloaded_TamperedAfterAdoption_IsIgnored()
    {
        WriteIncluded(TestCatalog.Json(number: 1));
        var path = WriteDownloaded(TestCatalog.Json("2026-12-05", number: 2));
        File.WriteAllText(path, TestCatalog.Json("2026-12-05", number: 2).Replace("ZhengPeng7", "Altro"));
        var sel = Store().Load(_log.Add);
        Assert.False(sel.Downloaded);
        Assert.Contains(_log, l => l.Contains("firma"));
    }

    [Fact]
    public void Downloaded_SignedWithAnotherKey_IsIgnored()
    {
        WriteIncluded(TestCatalog.Json(number: 1));
        WriteDownloaded(TestCatalog.Json("2026-12-05", number: 2), CatalogSignature.GenerateKeys().PrivatePem);
        Assert.False(Store().Load(_log.Add).Downloaded);
    }

    [Fact]
    public void Downloaded_WithoutSignature_IsIgnored()
    {
        WriteIncluded(TestCatalog.Json(number: 1));
        var path = WriteDownloaded(TestCatalog.Json("2026-12-05", number: 2));
        File.Delete(path + ".sig");
        Assert.False(Store().Load(_log.Add).Downloaded);
    }

    [Fact]
    public void BrokenIncluded_FallsBackToSignedDownloaded()
    {
        WriteIncluded("{ rotto");
        WriteDownloaded(TestCatalog.Json("2026-11-01", number: 1));
        var sel = Store().Load(_log.Add);
        Assert.True(sel.Downloaded);
        Assert.Contains(_log, l => l.Contains(Included));
    }

    [Fact]
    public void Adopt_SwitchesThePairTogether_AndLeavesTheOldFolder()
    {
        WriteIncluded(TestCatalog.Json(number: 1));
        var first = WriteDownloaded(TestCatalog.Json(number: 2));
        var second = WriteDownloaded(TestCatalog.Json(number: 3));
        Assert.NotEqual(Path.GetDirectoryName(first), Path.GetDirectoryName(second));
        Assert.True(Directory.Exists(Path.GetDirectoryName(first)));
        Assert.True(File.Exists(second + ".sig"));
        Assert.Equal(3, Store().Load().Catalog.Number);
    }

    [Fact]
    public void Adopt_OldFolderInUse_StaysAndTheNewPairIsUsed()
    {
        // Il motore potrebbe leggere la cartella vecchia proprio adesso: non si cancella, non importa.
        WriteIncluded(TestCatalog.Json(number: 1));
        var first = WriteDownloaded(TestCatalog.Json(number: 2));
        using (File.Open(first, FileMode.Open, FileAccess.Read, FileShare.Read))
            WriteDownloaded(TestCatalog.Json(number: 3));
        Assert.Equal(3, Store().Load().Catalog.Number);
    }

    [Fact]
    public void Adopt_DoesNotDeleteThePreviousFolder_ACommandMayStillPointToIt()
    {
        WriteIncluded(TestCatalog.Json(number: 1));
        var v2 = WriteDownloaded(TestCatalog.Json(number: 2));
        var v3 = WriteDownloaded(TestCatalog.Json(number: 3));
        var v4 = WriteDownloaded(TestCatalog.Json(number: 4));
        Assert.True(File.Exists(v2));
        Assert.True(File.Exists(v3));
        Assert.True(File.Exists(v4));
    }

    [Fact]
    public void PruneOldVersions_KeepsTheCurrentAndThePreviousOnly()
    {
        WriteIncluded(TestCatalog.Json(number: 1));
        var v2 = WriteDownloaded(TestCatalog.Json(number: 2));
        var v3 = WriteDownloaded(TestCatalog.Json(number: 3));
        var v4 = WriteDownloaded(TestCatalog.Json(number: 4));
        Store().PruneOldVersions();
        Assert.False(File.Exists(v2));
        Assert.True(File.Exists(v3));
        Assert.True(File.Exists(v4));
        Assert.Equal(4, Store().Load().Catalog.Number);
    }

    [Fact]
    public void PruneOldVersions_WithNothingDownloaded_DoesNothing()
    {
        Store().PruneOldVersions();
        Directory.CreateDirectory(Downloaded);
        Store().PruneOldVersions();
    }

    [Theory]
    [InlineData("..\\fuori")]
    [InlineData("C:\\altrove")]
    [InlineData("")]
    public void Pointer_ToAnythingButASimpleFolderName_IsIgnored(string pointer)
    {
        Directory.CreateDirectory(Downloaded);
        File.WriteAllText(Path.Combine(Downloaded, "attuale.txt"), pointer);
        Assert.Null(Store().DownloadedPath);
    }

    [Fact]
    public void DefaultDownloadedDirectory_IsUnderLocalAppData()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BackDropped", "catalogo"),
            CatalogStore.DefaultDownloadedDirectory);
    }
}
