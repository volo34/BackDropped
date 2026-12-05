namespace BackDropped.Core.Tests;

public sealed class ModelTextsTests
{
    [Theory]
    [InlineData(0, "0 MB")]
    [InlineData(400_000, "meno di 1 MB")]
    [InlineData(445_000_000, "445 MB")]
    [InlineData(999_400_000, "999 MB")]
    [InlineData(1_135_000_000, "1,1 GB")]
    [InlineData(12_000_000_000, "12 GB")]
    public void Size(long bytes, string text) => Assert.Equal(text, ModelTexts.Size(bytes));

    [Fact]
    public void Status_OfEveryState()
    {
        Assert.Equal("Scaricato · 445 MB", ModelTexts.Status(new ModelState(ModelStatus.Installed, 445_000_000), checking: false));
        Assert.Equal("Non scaricato", ModelTexts.Status(new ModelState(ModelStatus.NotInstalled), checking: false));
        Assert.Equal("In attesa…", ModelTexts.Status(new ModelState(ModelStatus.Queued), checking: false));
        Assert.Equal("Download in corso…", ModelTexts.Status(new ModelState(ModelStatus.Downloading), checking: false));
        Assert.Equal("120 MB di 445 MB", ModelTexts.Status(new ModelState(ModelStatus.Downloading, 0, 120_000_000, 445_000_000), checking: false));
        Assert.Equal("Annullamento…", ModelTexts.Status(new ModelState(ModelStatus.Cancelling), checking: false));
        Assert.Equal("Rimozione…", ModelTexts.Status(new ModelState(ModelStatus.Removing), checking: false));
        Assert.Equal("Non supportato", ModelTexts.Status(new ModelState(ModelStatus.Unsupported), checking: false));
        Assert.Equal("Verifica…", ModelTexts.Status(ModelState.Unknown, checking: true));
        Assert.Equal("", ModelTexts.Status(ModelState.Unknown, checking: false));
    }

    [Fact]
    public void Facts_SizeAndLicense()
    {
        var m = TestCatalog.Default.Find("birefnet_hr_matting")!;
        Assert.Equal("Circa 420 MB · Licenza MIT", ModelTexts.Facts(m, usedBy: []));
        Assert.Equal("Licenza MIT · In uso per Media e Alta.",
            ModelTexts.Facts(m, usedBy: ["Media", "Alta"], installed: true));
        Assert.Equal("Licenza MIT", ModelTexts.Facts(m, usedBy: [], installed: true));
        Assert.Equal("Circa 420 MB · Licenza MIT · In uso per Bassa.",
            ModelTexts.Facts(m, usedBy: ["Bassa"]));
        Assert.Equal("Circa 420 MB · Licenza MIT · In uso per Bassa, Media e Alta.",
            ModelTexts.Facts(m, usedBy: ["Bassa", "Media", "Alta"]));
    }

    [Fact]
    public void Facts_WithoutLicense()
    {
        var m = TestCatalog.Default.Find("ben2")! with { License = "" };
        Assert.Equal("Circa 380 MB", ModelTexts.Facts(m, usedBy: []));
    }

    [Theory]
    [InlineData("birefnet_lite", "(predefinito per Bassa)")]
    [InlineData("birefnet_hr_matting", "(predefinito per Alta)")]
    [InlineData("birefnet_matting", "(predefinito per Media)")]
    [InlineData("birefnet_dynamic_matting", "")]
    [InlineData("sconosciuto", "")]
    public void DefaultNote_NamesTheQualities(string key, string text) => Assert.Equal(text, ModelTexts.DefaultNote(key));

    [Theory]
    [InlineData(0, 10, "0 scaricati su 10")]
    [InlineData(1, 10, "1 scaricato su 10")]
    [InlineData(3, 10, "3 scaricati su 10")]
    public void InstalledCount(int installed, int total, string text) => Assert.Equal(text, ModelTexts.InstalledCount(installed, total));

    [Fact]
    public void CatalogDate_InItalian()
    {
        Assert.Equal("Catalogo aggiornato il 1 dicembre 2026", ModelTexts.CatalogUpdated(new DateOnly(2026, 12, 1)));
        Assert.Equal("Catalogo mancante. Reinstalla l'app.", ModelTexts.CatalogUpdated(DateOnly.MinValue));
    }

    [Fact]
    public void Retired_NamesTheQualityAndTheModelInUse()
    {
        Assert.Equal("", ModelTexts.Retired(new Dictionary<string, string>(), TestCatalog.Default));
        Assert.Equal("Qualità Alta: fallback su BiRefNet HR Matting.",
            ModelTexts.Retired(new Dictionary<string, string> { ["massima"] = "birefnet_vecchio" }, TestCatalog.Default));
        Assert.Equal("Qualità Bassa: fallback su BiRefNet Lite. Qualità Alta: fallback su BiRefNet HR Matting.",
            ModelTexts.Retired(new Dictionary<string, string> { ["massima"] = "x", ["veloce"] = "y" }, TestCatalog.Default));
    }
}
