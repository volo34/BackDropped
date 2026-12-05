namespace BackDropped.Core.Tests;

public sealed class CatalogTests
{
    private static string Entry(string key = "nuovo", string loader = "transformers_seg", string? revision = TestCatalog.Rev1,
        string repo = "Org/Nuovo", bool selector = true, string name = "Nuovo", string extra = "") =>
        $$"""
        , {
          "chiave": "{{key}}", "nome": "{{name}}", "descrizione": "Prova.", "caricatore": "{{loader}}",
          "repo": "{{repo}}", {{(revision is null ? "" : $"\"revisione\": \"{revision}\",")}}
          "dimensione_mb": 10, "licenza": "MIT", "nel_selettore": {{(selector ? "true" : "false")}}{{extra}}
        }
        """;

    [Fact]
    public void Parse_ReadsTheFourModelsInOrder()
    {
        var c = TestCatalog.Default;
        Assert.Equal(1, c.SchemaVersion);
        Assert.Equal(1, c.Number);
        Assert.Equal(new DateOnly(2026, 12, 1), c.Updated);
        Assert.Equal(["birefnet_hr_matting", "birefnet_matting", "birefnet_lite", "ben2"], c.Models.Select(m => m.Key));
        var m = c.Models[0];
        Assert.Equal("BiRefNet HR Matting", m.Name);
        Assert.Equal("transformers_seg", m.Loader);
        Assert.Equal("ZhengPeng7/BiRefNet_HR-matting", m.Repo);
        Assert.Equal(TestCatalog.Rev1, m.Revision);
        Assert.Equal(420, m.SizeMb);
        Assert.Equal("MIT", m.License);
        Assert.True(m.InSelector);
        Assert.False(c.Models[3].InSelector);
    }

    [Fact]
    public void Choices_AreTheSelectorModelsInOrder_WithTheApprovedDetail()
    {
        var c = TestCatalog.Default;
        Assert.Equal(["birefnet_hr_matting", "birefnet_matting", "birefnet_lite"], c.Choices.Select(x => x.Key));
        Assert.Equal(["BiRefNet HR Matting", "BiRefNet Matting", "BiRefNet Lite"], c.Choices.Select(x => x.Name));
        Assert.Equal("Il più accurato. Circa 70 s per foto con il processore, 2 s con scheda video NVIDIA.", c.Choices[0].Detail);
        Assert.Equal("Quasi accurato come BiRefNet HR Matting, più veloce. Circa 27 s per foto con il processore, meno di 1 s con scheda video NVIDIA.",
            c.Choices[1].Detail);
        Assert.True(c.IsChoice("birefnet_lite"));
        Assert.False(c.IsChoice("ben2"));
        Assert.False(c.IsChoice("rmbg2"));
    }

    [Theory]
    [InlineData(", \"risoluzione\": 1e999, \"tempi\": { \"cpu_s\": 1e400, \"gpu_s\": -1e999 }")]
    [InlineData(", \"risoluzione\": 1e12")]
    [InlineData(", \"risoluzione\": -1e300")]
    public void Parse_NumbersOutOfRange_IgnoredNotThrown(string extra)
    {
        var m = Catalog.Parse(TestCatalog.Json(extraModels: Entry(extra: extra))).Find("nuovo")!;
        Assert.Null(m.Resolution);
        Assert.Null(m.CpuSeconds);
        Assert.Null(m.GpuSeconds);
    }

    [Fact]
    public void Parse_LoneSurrogateInAString_IsACatalogException()
    {
        var json = TestCatalog.Json(extraModels: Entry(name: "\\uD800"));
        Assert.Throws<CatalogException>(() => Catalog.Parse(json));
    }

    [Theory]
    [InlineData(", \"consigliato\": true", true)]
    [InlineData("", false)]
    [InlineData(", \"consigliato\": false", false)]
    [InlineData(", \"consigliato\": \"true\"", false)]
    [InlineData(", \"consigliato\": 1", false)]
    [InlineData(", \"consigliato\": null", false)]
    public void Parse_Recommended_OnlyTheBooleanTrue(string extra, bool expected)
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: Entry(extra: extra)));
        Assert.Equal(expected, c.Find("nuovo")!.Recommended);
        Assert.Equal(expected, c.Choices.Single(x => x.Key == "nuovo").Recommended);
    }

    [Fact]
    public void ToChoice_CarriesRecommended()
    {
        var m = Catalog.Parse(TestCatalog.Json(extraModels: Entry(extra: ", \"consigliato\": true"))).Find("nuovo")!;
        Assert.Equal(new ModelChoice("nuovo", "Nuovo", "Prova.", true), m.ToChoice());
        Assert.False((m with { Recommended = false }).ToChoice().Recommended);
    }

    [Fact]
    public void ModelChoice_ToString_IsTheNameWithDefaultNoteAndSaysIfRecommended()
    {
        Assert.Equal("BiRefNet Dynamic Matting", new ModelChoice("birefnet_dynamic_matting", "BiRefNet Dynamic Matting", "Dettaglio.").ToString());
        Assert.Equal("BiRefNet Dynamic Matting, consigliato",
            new ModelChoice("birefnet_dynamic_matting", "BiRefNet Dynamic Matting", "Dettaglio.", true).ToString());
        Assert.Equal("BiRefNet Lite (predefinito per Bassa)", new ModelChoice("birefnet_lite", "BiRefNet Lite", "Dettaglio.", false).ToString());
        Assert.Equal("BiRefNet Matting (predefinito per Media), consigliato",
            new ModelChoice("birefnet_matting", "BiRefNet Matting", "Dettaglio.", true).ToString());
        Assert.Equal("BiRefNet HR Matting (predefinito per Alta), consigliato",
            new ModelChoice("birefnet_hr_matting", "BiRefNet HR Matting", "Dettaglio.", true).ToString());
    }

    [Fact]
    public void ModelChoice_DefaultNote_OnlyForDefaultModels()
    {
        Assert.True(new ModelChoice("birefnet_lite", "BiRefNet Lite", "").IsDefault);
        Assert.False(new ModelChoice("birefnet_dynamic_matting", "BiRefNet Dynamic Matting", "").IsDefault);
        Assert.Equal("", new ModelChoice("birefnet_dynamic_matting", "BiRefNet Dynamic Matting", "").DefaultNote);
    }

    [Fact]
    public void Detail_IsTheDescriptionOfTheCatalog()
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: Entry()));
        Assert.Equal("Prova.", c.Find("nuovo")!.Detail);
    }

    [Fact]
    public void DescriptionFor_WithTheEnglishField_PicksByLanguage()
    {
        var m = Catalog.Parse(TestCatalog.Json(extraModels: Entry(extra: ", \"descrizione_en\": \" Test. \""))).Find("nuovo")!;
        Assert.Equal("Test.", m.DescriptionEn);
        Assert.Equal("Prova.", m.DescriptionFor("it"));
        Assert.Equal("Prova.", m.DescriptionFor("IT"));
        Assert.Equal("Test.", m.DescriptionFor("en"));
        Assert.Equal("Test.", m.DescriptionFor("de")); // inglese in ogni altro caso
        Assert.Equal("Test.", m.DescriptionFor(null));
        Assert.Equal("Prova.", m.Detail);
    }

    [Fact]
    public void Detail_Choices_FollowTheAppLanguage()
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: Entry(extra: ", \"descrizione_en\": \"Test.\"")));
        Assert.Equal("Prova.", c.Find("nuovo")!.Detail);
        Assert.Equal("Prova.", c.Choices.Single(x => x.Key == "nuovo").Detail);
        using var english = Lang.Use(italian: false);
        Assert.Equal("Test.", c.Find("nuovo")!.Detail);
        Assert.Equal("Test.", c.Find("nuovo")!.ToChoice().Detail);
        Assert.Equal("Test.", c.Choices.Single(x => x.Key == "nuovo").Detail);
        Assert.Equal("Test.", ModelRules.ChoicesFor(c, _ => true, statusKnown: true, current: "nuovo").Single(x => x.Key == "nuovo").Detail);
    }

    [Theory]
    [InlineData("")]                                // campo assente (catalogo fino al numero 6)
    [InlineData(", \"descrizione_en\": \"  \"")]
    [InlineData(", \"descrizione_en\": null")]
    [InlineData(", \"descrizione_en\": 5")]
    [InlineData(", \"descrizione_en\": [\"Test.\"]")]
    [InlineData(", \"descrizione_en\": {\"testo\": \"Test.\"}")]
    public void DescriptionFor_WithoutAUsableEnglishField_FallsBackToItalian(string extra)
    {
        var m = Catalog.Parse(TestCatalog.Json(extraModels: Entry(extra: extra))).Find("nuovo")!;
        Assert.Null(m.DescriptionEn);
        Assert.Equal("Prova.", m.DescriptionFor("en"));
        Assert.Equal("Prova.", m.DescriptionFor("it"));
    }

    [Fact]
    public void RepoCatalog_EveryEntryHasTheEnglishDescription()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "removebg", "presets.py")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var c = Catalog.Load(Path.Combine(dir!.FullName, "removebg", "catalogo.json"));
        Assert.All(c.Models, m => Assert.False(string.IsNullOrWhiteSpace(m.DescriptionEn), m.Key));
        Assert.Equal("The most accurate, the slowest.", c.Find("birefnet_hr_matting")!.DescriptionFor("en"));
    }

    [Fact]
    public void Parse_NewModelOfAKnownFamily_IsJustANewEntry()
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: Entry()));
        Assert.True(c.IsChoice("nuovo"));
        Assert.Equal(5, c.Models.Count);
    }

    [Theory]
    [InlineData(null)]                                          // revisione mancante
    [InlineData("main")]                                        // un ramo, non un commit
    [InlineData("111111111111111111111111111111111111111")]     // 39 caratteri
    [InlineData("GGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGG")]    // non esadecimale
    public void Parse_EntryWithoutAFixedRevision_IsDropped(string? revision)
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: Entry(revision: revision)));
        Assert.Null(c.Find("nuovo"));
        Assert.Equal(4, c.Models.Count);
    }

    [Theory]
    [InlineData("Nuovo Modello")]       // spazio: diventa un argomento del motore
    [InlineData("--catalogo")]
    [InlineData("")]
    public void Parse_EntryWithAnUnsafeKey_IsDropped(string key)
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: Entry(key: key)));
        Assert.Equal(4, c.Models.Count);
    }

    [Theory]
    [InlineData("https://example.com/x")]
    [InlineData("Org")]
    [InlineData("Org/../x")]
    public void Parse_EntryWithABadRepo_IsDropped(string repo)
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: Entry(repo: repo)));
        Assert.Null(c.Find("nuovo"));
    }

    [Fact]
    public void Parse_EntryWithoutName_IsDropped()
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: Entry(name: "")));
        Assert.Null(c.Find("nuovo"));
    }

    [Fact]
    public void Parse_UnknownLoader_IsKept_TheEngineDecidesIfItIsSupported()
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: Entry(loader: "famiglia_futura")));
        Assert.Equal("famiglia_futura", c.Find("nuovo")!.Loader);
    }

    [Fact]
    public void Parse_DuplicateKey_KeepsTheFirst()
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: Entry(key: "birefnet_lite", name: "Doppione")));
        Assert.Equal("BiRefNet Lite", c.Find("birefnet_lite")!.Name);
        Assert.Equal(4, c.Models.Count);
    }

    [Fact]
    public void Parse_UnknownFields_AreIgnored()
    {
        var json = TestCatalog.Json().Replace("\"versione_schema\": 1,", "\"versione_schema\": 1, \"futuro\": {\"a\": 1},");
        Assert.Equal(4, Catalog.Parse(json).Models.Count);
    }

    [Theory]
    [InlineData("{ non json")]
    [InlineData("[]")]
    [InlineData("{\"aggiornato\":\"2026-12-01\",\"modelli\":[]}")]
    [InlineData("{\"versione_schema\":2,\"aggiornato\":\"2026-12-01\",\"modelli\":[]}")]
    [InlineData("{\"versione_schema\":1,\"aggiornato\":\"ieri\",\"modelli\":[]}")]
    [InlineData("{\"versione_schema\":1,\"aggiornato\":\"2026-12-01\"}")]
    [InlineData("{\"versione_schema\":1,\"numero\":\"2\",\"aggiornato\":\"2026-12-01\",\"modelli\":[]}")]
    [InlineData("{\"versione_schema\":1,\"numero\":-1,\"aggiornato\":\"2026-12-01\",\"modelli\":[]}")]
    [InlineData("{\"versione_schema\":1,\"numero\":1.5,\"aggiornato\":\"2026-12-01\",\"modelli\":[]}")]
    public void Parse_BrokenOrUnsupportedRoot_Throws(string json)
    {
        Assert.Throws<CatalogException>(() => Catalog.Parse(json));
    }

    [Fact]
    public void MissingDefaults_ListsPresetModelsNotInTheSelector()
    {
        Assert.Empty(TestCatalog.Default.MissingDefaults());
        var json = TestCatalog.Json().Replace("\"chiave\": \"birefnet_lite\"", "\"chiave\": \"altro\"");
        Assert.Equal(["birefnet_lite"], Catalog.Parse(json).MissingDefaults());
    }

    [Fact]
    public void Number_MissingIsZero()
    {
        Assert.Equal(0, Catalog.Parse("{\"versione_schema\":1,\"aggiornato\":\"2026-12-01\",\"modelli\":[]}").Number);
        Assert.Equal(7, Catalog.Parse(TestCatalog.Json(number: 7)).Number);
    }

    [Fact]
    public void RepoCatalog_HasNoCarriageReturn_AndItsSignatureVerifiesWithTheEmbeddedKey()
    {
        // I1: i byte firmati devono essere quelli del blob servito da GitHub (LF, .gitattributes -text).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "removebg", "presets.py")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, "removebg", "catalogo.json");
        Assert.True(File.Exists(path), $"Manca il catalogo del repository: {path}");
        var bytes = File.ReadAllBytes(path);
        Assert.DoesNotContain((byte)'\r', bytes);
        var blob = GitBlob(dir.FullName, "removebg/catalogo.json");
        if (blob is not null) Assert.Equal(blob, bytes);
        var sig = path + ".sig";
        Assert.True(File.Exists(sig), $"Manca la firma del catalogo: {sig}");
        Assert.True(CatalogSignature.Verify(blob ?? bytes, File.ReadAllText(sig), CatalogSignature.EmbeddedPublicKey));
    }

    // Il contenuto del file come e' nel commit (HEAD), o null se git non c'e'.
    private static byte[]? GitBlob(string repo, string path)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git", $"show HEAD:{path}")
            {
                WorkingDirectory = repo,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            using var ms = new MemoryStream();
            p.StandardOutput.BaseStream.CopyTo(ms);
            p.WaitForExit();
            return p.ExitCode == 0 ? ms.ToArray() : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [Fact]
    public void Empty_HasNoModels()
    {
        Assert.Empty(Catalog.Empty.Models);
        Assert.False(Catalog.Empty.IsChoice("birefnet_lite"));
    }

    [Fact]
    public void RepoCatalog_IfPresent_IsValidAndHasEveryPresetDefaultInTheSelector()
    {
        // Il catalogo vero (removebg/catalogo.json) lo scrive il motore: quando c'e', l'app deve
        // saperlo leggere e ogni modello predefinito dei preset deve essere proponibile.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "removebg", "presets.py")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, "removebg", "catalogo.json");
        if (!File.Exists(path)) return;
        var c = Catalog.Parse(File.ReadAllText(path));
        Assert.Empty(c.MissingDefaults());
    }
}
