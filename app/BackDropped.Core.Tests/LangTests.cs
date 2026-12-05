using System.Globalization;
using System.Runtime.CompilerServices;

namespace BackDropped.Core.Tests;

internal static class TestLanguage
{
    // I testi attesi nei test sono italiani qualunque sia la lingua di Windows del PC che li fa girare;
    // l'inglese lo provano i test con Lang.Use(false), che vale solo nel loro flusso.
#pragma warning disable CA2255 // ModuleInitializer in una libreria: qui e' proprio l'assembly dei test.
    [ModuleInitializer]
    internal static void ItalianByDefault() => Lang.SetDefault(italian: true);
#pragma warning restore CA2255
}

/// <summary>La scelta della lingua e i testi principali in inglese.</summary>
public sealed class LangTests
{
    [Theory]
    [InlineData("it-IT", true)]
    [InlineData("it-CH", true)]
    [InlineData("it", true)]
    [InlineData("en-US", false)]
    [InlineData("en-GB", false)]
    [InlineData("de-DE", false)]
    [InlineData("fr-FR", false)]
    public void Detect_ItalianOnlyForItalianUi(string culture, bool italian) =>
        Assert.Equal(italian, Lang.Detect(null, CultureInfo.GetCultureInfo(culture)));

    [Theory]
    [InlineData("en", "it-IT", false)]
    [InlineData("EN", "it-IT", false)]
    [InlineData("it", "de-DE", true)]
    [InlineData(" it ", "en-US", true)]
    [InlineData("", "it-IT", true)]
    [InlineData("fr", "it-IT", true)]
    [InlineData("fr", "en-US", false)]
    [InlineData(" IT-it ", "en-US", true)]   // come il motore: maiuscole e regione
    [InlineData("en_US", "it-IT", false)]
    [InlineData("it_IT.UTF-8", "en-US", true)]
    public void Detect_VariableForcesOnlyItOrEn(string value, string culture, bool italian) =>
        Assert.Equal(italian, Lang.Detect(value, CultureInfo.GetCultureInfo(culture)));

    [Fact]
    public void Code_IsTheTwoLetterLanguage()
    {
        Assert.Equal("it", Lang.Code);
        using var english = Lang.Use(italian: false);
        Assert.Equal("en", Lang.Code);
    }

    [Fact]
    public void Use_ForcesAndRestores()
    {
        Assert.True(Lang.IsItalian);
        using (Lang.Use(italian: false))
        {
            Assert.False(Lang.IsItalian);
            Assert.Equal("en-US", Lang.Tag);
            Assert.Equal("Settings", UiTexts.Settings);
        }
        Assert.True(Lang.IsItalian);
        Assert.Equal("it-IT", Lang.Tag);
        Assert.Equal("Impostazioni", UiTexts.Settings);
    }

    [Fact]
    public async Task Use_FlowsIntoTasks()
    {
        using var english = Lang.Use(italian: false);
        Assert.Equal("Remove background", await Task.Run(() => ShellMenu.ParentText));
    }

    [Fact]
    public void English_Qualities()
    {
        using var english = Lang.Use(italian: false);
        Assert.Equal(["Low", "Medium", "High"], ModelCatalog.Presets.Select(p => ModelCatalog.QualityName(p.Key)));
        Assert.Equal(["Low quality", "Medium quality", "High quality"], ModelCatalog.Presets.Select(p => p.Label));
        Assert.Equal("(default for High)", ModelTexts.DefaultNote("birefnet_hr_matting"));
        Assert.Equal("(default for Low)", ModelTexts.DefaultNote("birefnet_lite"));
        Assert.Equal("Recommended", UiTexts.Recommended);
    }

    [Fact]
    public void English_ShellMenu()
    {
        using var english = Lang.Use(italian: false);
        Assert.Equal("Remove background", ShellMenu.ParentText);
        Assert.Equal("Settings…", ShellMenu.SettingsText);
        Assert.Equal(["Low quality", "Medium quality", "High quality"], ShellMenu.PresetEntries().Select(e => e.Text));
    }

    [Theory]
    [InlineData(0, "0 MB")]
    [InlineData(400_000, "less than 1 MB")]
    [InlineData(445_000_000, "445 MB")]
    [InlineData(1_135_000_000, "1.1 GB")]
    [InlineData(12_000_000_000, "12 GB")]
    public void English_Size(long bytes, string text)
    {
        using var english = Lang.Use(italian: false);
        Assert.Equal(text, ModelTexts.Size(bytes));
    }

    [Fact]
    public void English_ModelTexts()
    {
        using var english = Lang.Use(italian: false);
        Assert.Equal("Downloaded · 445 MB", ModelTexts.Status(new ModelState(ModelStatus.Installed, 445_000_000), checking: false));
        Assert.Equal("Not downloaded", ModelTexts.Status(new ModelState(ModelStatus.NotInstalled), checking: false));
        Assert.Equal("120 MB of 445 MB", ModelTexts.Status(new ModelState(ModelStatus.Downloading, 0, 120_000_000, 445_000_000), checking: false));
        var m = TestCatalog.Default.Find("birefnet_hr_matting")!;
        Assert.Equal("About 420 MB · License MIT", ModelTexts.Facts(m, usedBy: []));
        Assert.Equal("License MIT · In use for Medium and High.", ModelTexts.Facts(m, usedBy: ["Medium", "High"], installed: true));
        Assert.Equal("Catalog updated December 4, 2026", ModelTexts.CatalogUpdated(new DateOnly(2026, 12, 4)));
        Assert.Equal("Catalog missing. Reinstall the app.", ModelTexts.CatalogUpdated(DateOnly.MinValue));
        Assert.Equal("3 of 10 downloaded", ModelTexts.InstalledCount(3, 10));
        Assert.Equal("Birefnet, recommended", new ModelChoice("k", "Birefnet", "", Recommended: true).ToString());
    }

    [Fact]
    public void Italian_DatesAndNumbersStayItalian()
    {
        Assert.Equal("Catalogo aggiornato il 4 dicembre 2026", ModelTexts.CatalogUpdated(new DateOnly(2026, 12, 4)));
        Assert.Equal("1,1 GB", ModelTexts.Size(1_135_000_000));
        Assert.Equal("2,5 GB", NvidiaTexts.DownloadSize);
    }

    [Fact]
    public void English_QueueTexts()
    {
        using var english = Lang.Use(italian: false);
        Assert.Equal("Background removed from 1 photo", QueueTexts.FinishedTitle(1));
        Assert.Equal("Background removed from 3 photos", QueueTexts.FinishedTitle(3));
        Assert.Equal("2 photos canceled. The images are in the same folder as the originals. Closing in 1 second.",
            QueueTexts.CountdownMessage(2, 1));
        Assert.Equal("1 photo failed", QueueTexts.FailedTitle(1));
        Assert.Equal("The other 4 are ready.", QueueTexts.FailedMessage(4));
        Assert.Equal("Same output file as cat.jpg.", QueueTexts.SameOutput(@"C:\x\cat.jpg"));
    }

    [Fact]
    public void English_StatusAndErrors()
    {
        using var english = Lang.Use(italian: false);
        Assert.Equal("Removing background", StageProgress.Label("inference"));
        Assert.Equal("Preparing… The first photo takes longer.", QueueController.LoadingStatus);
        Assert.Equal("Processing stopped unexpectedly. See the log for details.", QueueController.UnexpectedStopMessage);
        Assert.Equal("Error in the configuration file. See the log for details.", SettingsFileException.UserMessage);
        Assert.Equal("Windows App Runtime is missing. Install it now?", RuntimeRepairTexts.Ask);
        Assert.Equal("NVIDIA graphics card support", NvidiaTexts.Header);
        Assert.Equal("2.5 GB", NvidiaTexts.DownloadSize);
        Assert.Equal("Version 1.2.3 available", UpdateTexts.Available(new ReleaseInfo(new Version(1, 2, 3), null)));
        var ex = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["--preset", "x", "a.jpg"]));
        Assert.Equal("Invalid --preset value: \"x\". Allowed values: veloce (Low), normale (Medium), massima (High).", ex.Message);
    }

    // Ogni testo dello XAML esiste nelle due lingue e non e' lo stesso in entrambe (salvo nomi propri).
    [Fact]
    public void UiTexts_AllTranslated()
    {
        var props = typeof(UiTexts).GetProperties().Where(p => p.PropertyType == typeof(string)).ToList();
        Assert.NotEmpty(props);
        foreach (var p in props)
        {
            var it = (string)p.GetValue(null)!;
            string en;
            using (Lang.Use(italian: false)) en = (string)p.GetValue(null)!;
            Assert.False(string.IsNullOrWhiteSpace(it), p.Name);
            Assert.False(string.IsNullOrWhiteSpace(en), p.Name);
            Assert.True(it != en, $"{p.Name}: «{it}» uguale nelle due lingue");
        }
    }
}
