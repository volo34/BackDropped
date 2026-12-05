using System.Text.Json.Nodes;

namespace BackDropped.Core.Tests;

public sealed class ModelSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rb-ms-" + Guid.NewGuid().ToString("N"));
    private string P => Path.Combine(_dir, "s.json");

    public ModelSettingsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly Dictionary<string, string> None = [];
    private static readonly Catalog C = TestCatalog.Default;

    // ---- predefiniti ----

    [Fact]
    public void Defaults_MatchPresetsPy()
    {
        // La tabella in C# deve coincidere con removebg/presets.py: e' il motore a decidere.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "removebg", "presets.py")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var text = File.ReadAllText(Path.Combine(dir!.FullName, "removebg", "presets.py"));
        var found = System.Text.RegularExpressions.Regex
            .Matches(text, "Preset\\(\"(\\w+)\", \"(\\w+)\"")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        Assert.Equal(3, found.Count);
        Assert.Equal(found.OrderBy(x => x.Key), ModelCatalog.DefaultModels.OrderBy(x => x.Key));
    }

    [Fact]
    public void Selector_HasTheThreeModelsInOrder()
    {
        Assert.Equal(["birefnet_hr_matting", "birefnet_matting", "birefnet_lite"],
            C.Choices.Select(c => c.Key));
        Assert.Equal(["BiRefNet HR Matting", "BiRefNet Matting", "BiRefNet Lite"],
            C.Choices.Select(c => c.Name));
    }

    [Fact]
    public void RetiredModel_Ben2_IsNoLongerAChoice()
    {
        Assert.False(C.IsChoice("ben2"));
    }

    [Fact]
    public void RetiredModel_Ben2_InTheFile_UsesTheDefault_WithoutBlockingThePhotos()
    {
        // Fase 2e (review I3): un nome ben formato che il catalogo non propone non blocca le foto:
        // vale il predefinito della qualita', la scelta resta nel file e va in RetiredModels.
        File.WriteAllText(P, "{\"Models\":{\"normale\":\"ben2\",\"veloce\":\"birefnet_matting\"},\"Device\":\"cpu\"}");
        var strict = EngineSettings.Load(P, @"C:\log", C);
        Assert.Equal("birefnet_matting", strict.ModelFor("normale"));
        Assert.Equal("birefnet_matting", strict.ModelFor("veloce"));
        Assert.False(strict.Models.ContainsKey("normale"));
        Assert.Equal(new Dictionary<string, string> { ["normale"] = "ben2" }, strict.RetiredModels);
        Assert.Contains("ben2", File.ReadAllText(P));
        var s = EngineSettings.LoadLenient(P, @"C:\log", C);
        Assert.Equal(new Dictionary<string, string> { ["normale"] = "ben2" }, s.RetiredModels);
        Assert.Equal("birefnet_matting", s.ModelFor("normale"));
        Assert.Equal("birefnet_matting", s.ModelFor("veloce"));
        Assert.Equal("cpu", s.Device);
        // Un salvataggio riscrive il file valido, senza ben2.
        EngineSettings.Save(P, C, new Dictionary<string, string> { ["veloce"] = "birefnet_matting" }, "cpu");
        Assert.DoesNotContain("ben2", File.ReadAllText(P));
        Assert.Equal("birefnet_matting", EngineSettings.Load(P, @"C:\log", C).ModelFor("normale"));
    }

    // ---- Load ----

    [Fact]
    public void Load_Missing_DeviceAutoAndNoModels()
    {
        var s = EngineSettings.Load(P, @"C:\log", C);
        Assert.Equal("auto", s.Device);
        Assert.Empty(s.Models);
        Assert.Equal("birefnet_matting", s.ModelFor("normale"));
    }

    [Fact]
    public void DefaultOfMedium_FollowsTheCode_ExplicitChoiceStays()
    {
        // Il file tiene solo le qualita' cambiate: chi non ha mai toccato Media prende il predefinito di
        // oggi (birefnet_matting dal 2026-12-04), chi l'ha scelta esplicitamente la conserva.
        File.WriteAllText(P, "{\"Models\":{\"veloce\":\"birefnet_matting\"}}");
        Assert.Equal("birefnet_matting", EngineSettings.Load(P, @"C:\log", C).ModelFor("normale"));
        File.WriteAllText(P, "{\"Models\":{\"normale\":\"birefnet_hr_matting\"}}");
        Assert.Equal("birefnet_hr_matting", EngineSettings.Load(P, @"C:\log", C).ModelFor("normale"));
    }

    [Fact]
    public void Load_ReadsModelsAndDevice()
    {
        File.WriteAllText(P, "{\"Models\":{\"normale\":\"birefnet_matting\"},\"Device\":\"cpu\"}");
        var s = EngineSettings.Load(P, @"C:\log", C);
        Assert.Equal("cpu", s.Device);
        Assert.Equal("birefnet_matting", s.ModelFor("normale"));
        Assert.Equal("birefnet_lite", s.ModelFor("veloce"));
    }

    [Theory]
    [InlineData("{\"Models\":{\"normale\":\"Rmbg 2!\"}}", "Rmbg 2!")]
    [InlineData("{\"Models\":{\"normale\":\"\"}}", "Media")]
    [InlineData("{\"Models\":{\"normale\":3}}", "Models")]
    [InlineData("{\"Models\":{\"turbo\":\"birefnet_lite\"}}", "turbo")]
    [InlineData("{\"Device\":\"cuda\"}", "cuda")]
    public void Load_BadValue_ThrowsWithPathAndValue(string json, string mentioned)
    {
        File.WriteAllText(P, json);
        var ex = Assert.Throws<SettingsFileException>(() => EngineSettings.Load(P, @"C:\log", C));
        Assert.Contains(P, ex.LogText);
        Assert.Contains(mentioned, ex.LogText);
    }

    [Fact]
    public void Load_BadFile_MessageIsShortAndTheDetailsGoToTheLog()
    {
        File.WriteAllText(P, "{\"Models\":{\"normale\":\"Rmbg 2!\"}}");
        var ex = Assert.Throws<SettingsFileException>(() => EngineSettings.Load(P, "log", C));
        Assert.Equal("Errore nel file di configurazione. Dettagli nel log.", ex.Message);
        Assert.Contains("nome di modello non valido per la qualità Media: Rmbg 2!", ex.LogText);
        Assert.EndsWith($"({P}): {ex.InnerException!.Message}", ex.LogText);
        File.WriteAllText(P, "null");
        Assert.Contains("il file è vuoto", Assert.Throws<SettingsFileException>(() => EngineSettings.Load(P, "log", C)).LogText);
    }

    [Fact]
    public void ResetFile_WritesTheDefaults_AndRepairsABrokenFile()
    {
        File.WriteAllText(P, "{ non json");
        Assert.Throws<SettingsFileException>(() => EngineSettings.Load(P, "log", C));
        EngineSettings.ResetFile(P);
        var s = EngineSettings.Load(P, "log", C);
        var missing = EngineSettings.Load(Path.Combine(Path.GetDirectoryName(P)!, "manca.json"), "log", C);
        Assert.Equal(missing.Device, s.Device);
        Assert.Equal(missing.PythonPath, s.PythonPath);
        Assert.Empty(s.Models);
        Assert.False(File.Exists(P + ".tmp"));
    }

    [Fact]
    public void ResetFile_WhenTheFileCannotBeWritten_Throws_AndLeavesTheOldFileAlone()
    {
        File.WriteAllText(P, "{ non json");
        // Il .tmp e' occupato da una cartella: la scrittura fallisce e il file attuale resta com'e'.
        Directory.CreateDirectory(P + ".tmp");
        Assert.ThrowsAny<Exception>(() => EngineSettings.ResetFile(P));
        Assert.Equal("{ non json", File.ReadAllText(P));
    }

    [Fact]
    public void ResetFile_KeepsTheBrokenFileAsBak_OverwritingAnOlderBak()
    {
        var bak = P + ".bak";
        Assert.Equal(bak, EngineSettings.BackupPath(P));
        File.WriteAllText(bak, "vecchio .bak");
        File.WriteAllText(P, "{ \"Device\": \"cpu\", errore di battitura");
        EngineSettings.ResetFile(P);
        Assert.Equal("{ \"Device\": \"cpu\", errore di battitura", File.ReadAllText(bak));
        Assert.Empty(EngineSettings.Load(P, "log", C).Models);

        // Nessun file da salvare: nessun .bak nuovo (quello di prima resta com'e').
        File.Delete(P);
        EngineSettings.ResetFile(P);
        Assert.Equal("{ \"Device\": \"cpu\", errore di battitura", File.ReadAllText(bak));
    }

    [Fact]
    public void ResetFile_WhenTheBakCannotBeWritten_Throws_AndLeavesTheFileAlone()
    {
        File.WriteAllText(P, "{ non json");
        Directory.CreateDirectory(P + ".bak");
        Assert.ThrowsAny<Exception>(() => EngineSettings.ResetFile(P));
        Assert.Equal("{ non json", File.ReadAllText(P));
    }

    [Fact]
    public void ResetFile_ReplacesAValidFile_AndCreatesTheFolder()
    {
        File.WriteAllText(P, new JsonObject { ["Device"] = "cpu", ["ControllaVersioni"] = false }.ToJsonString());
        EngineSettings.ResetFile(P);
        Assert.Equal("auto", EngineSettings.Load(P, "log", C).Device);
        Assert.True(EngineSettings.Load(P, "log", C).CheckUpdates);

        var nested = Path.Combine(Path.GetDirectoryName(P)!, "nuova", "s.json");
        EngineSettings.ResetFile(nested);
        Assert.True(File.Exists(nested));
    }

    // ---- Save ----

    [Fact]
    public void Save_PreservesOtherKeys()
    {
        File.WriteAllText(P, "{\"PythonPath\":\"X:\\\\py.exe\",\"EngineArgs\":[\"a\",\"b\"],\"LogDirectory\":\"L:\\\\l\",\"WorkingDirectory\":\"W:\\\\w\"}");
        EngineSettings.Save(P, C, new Dictionary<string, string> { ["normale"] = "birefnet_hr_matting" }, "cpu");
        var s = EngineSettings.Load(P, @"C:\log", C);
        Assert.Equal(@"X:\py.exe", s.PythonPath);
        Assert.Equal(["a", "b"], s.EngineArgs);
        Assert.Equal(@"L:\l", s.LogDirectory);
        Assert.Equal(@"W:\w", s.WorkingDirectory);
        Assert.Equal("cpu", s.Device);
        Assert.Equal("birefnet_hr_matting", s.ModelFor("normale"));
    }

    [Fact]
    public void Save_WritesOnlyChangedPresetsAndNonAutoDevice()
    {
        EngineSettings.Save(P, C, new Dictionary<string, string>
        {
            ["veloce"] = "birefnet_lite",              // = predefinito: non si scrive
            ["normale"] = "birefnet_hr_matting",
        }, "auto");
        var root = JsonNode.Parse(File.ReadAllText(P))!.AsObject();
        Assert.False(root.ContainsKey("Device"));
        var models = root["Models"]!.AsObject();
        Assert.Equal(["normale"], models.Select(kv => kv.Key));
    }

    [Fact]
    public void Save_Defaults_RemovesKeys()
    {
        File.WriteAllText(P, "{\"Models\":{\"normale\":\"birefnet_matting\"},\"Device\":\"cpu\",\"PythonPath\":\"X:\\\\py.exe\"}");
        EngineSettings.Save(P, C, None, "auto");
        var root = JsonNode.Parse(File.ReadAllText(P))!.AsObject();
        Assert.False(root.ContainsKey("Models"));
        Assert.False(root.ContainsKey("Device"));
        Assert.Equal(@"X:\py.exe", (string?)root["PythonPath"]);
    }

    [Fact]
    public void Save_PythonPath_NullKeepsItAndValueWritesIt()
    {
        File.WriteAllText(P, "{\"PythonPath\":\"X:\\\\py.exe\"}");
        EngineSettings.Save(P, C, None, "cpu");
        Assert.Equal(@"X:\py.exe", EngineSettings.Load(P, @"C:\log", C).PythonPath);
        EngineSettings.Save(P, C, None, "cpu", @"Z:\other.exe");
        Assert.Equal(@"Z:\other.exe", EngineSettings.Load(P, @"C:\log", C).PythonPath);
    }

    [Fact]
    public void Save_OverwritesBrokenFile()
    {
        File.WriteAllText(P, "{ non json");
        EngineSettings.Save(P, C, None, "cpu");
        Assert.Equal("cpu", EngineSettings.Load(P, @"C:\log", C).Device);
    }

    [Fact]
    public void Save_OverInvalidFile_DropsUnknownKeysAndBadValues_KeepsValidOnes()
    {
        // Il file e' rotto (chiave sconosciuta, tipo sbagliato, modello non ammesso): dopo il salvataggio
        // deve essere valido, con le sole chiavi buone rimaste.
        File.WriteAllText(P, "{\"Foo\":1,\"PythonPath\":5,\"LogDirectory\":\"L:\\\\l\",\"EngineArgs\":[\"a\"],\"WorkingDirectory\":[1]}");
        Assert.ThrowsAny<InvalidOperationException>(() => EngineSettings.Load(P, @"C:\log", C));
        EngineSettings.Save(P, C, None, "cpu");
        var s = EngineSettings.Load(P, @"C:\log", C);
        Assert.Equal(@"L:\l", s.LogDirectory);
        Assert.Equal(["a"], s.EngineArgs);
        Assert.Equal(EngineSettings.DefaultPythonPath, s.PythonPath);
        var root = JsonNode.Parse(File.ReadAllText(P))!.AsObject();
        Assert.False(root.ContainsKey("Foo"));
        Assert.False(root.ContainsKey("WorkingDirectory"));
    }

    [Fact]
    public void Save_OverEngineArgsWithNonString_DropsThem()
    {
        File.WriteAllText(P, "{\"EngineArgs\":[\"a\", 2]}");
        EngineSettings.Save(P, C, None, "auto");
        Assert.Equal(["-P", "-m", "removebg"], EngineSettings.Load(P, @"C:\log", C).EngineArgs);
    }

    [Fact]
    public void Save_RootNotAnObject_WritesValidFile()
    {
        File.WriteAllText(P, "[]");
        EngineSettings.Save(P, C, None, "cpu");
        Assert.Equal("cpu", EngineSettings.Load(P, @"C:\log", C).Device);
    }

    [Fact]
    public void Save_MiscasedKey_IsKeptWithCanonicalName()
    {
        File.WriteAllText(P, "{\"pythonpath\":\"X:\\\\py.exe\",\"device\":\"cuda\",\"models\":{\"normale\":\"rmbg2\"}}");
        EngineSettings.Save(P, C, None, "auto");
        var root = JsonNode.Parse(File.ReadAllText(P))!.AsObject();
        Assert.Equal(["PythonPath"], root.Select(kv => kv.Key));
        Assert.Equal(@"X:\py.exe", EngineSettings.Load(P, @"C:\log", C).PythonPath);
    }

    [Fact]
    public void Save_DuplicateKeys_WritesValidFile()
    {
        File.WriteAllText(P, "{\"PythonPath\":\"A:\\\\a.exe\",\"PythonPath\":\"B:\\\\b.exe\"}");
        EngineSettings.Save(P, C, None, "cpu");
        var s = EngineSettings.Load(P, @"C:\log", C);
        Assert.Equal("cpu", s.Device);
    }

    [Fact]
    public void LoadLenient_DuplicateKeyInsideModels_DropsModelsAndKeepsTheRest()
    {
        File.WriteAllText(P, "{\"PythonPath\":\"X:\\\\py.exe\",\"Models\":{\"normale\":\"birefnet_lite\",\"normale\":\"birefnet_matting\"},\"Device\":\"cpu\"}");
        // Load stretto: o legge (ultimo vince) o da' l'errore d'impostazioni, mai un'altra eccezione.
        var ex = Record.Exception(() => EngineSettings.Load(P, @"C:\log", C));
        Assert.True(ex is null or InvalidOperationException, ex?.GetType().Name);
        var s = EngineSettings.LoadLenient(P, @"C:\log", C);
        Assert.Equal(@"X:\py.exe", s.PythonPath);
        Assert.Empty(s.Models);
        Assert.Equal("cpu", s.Device);
        EngineSettings.Save(P, C, None, "cpu");
        Assert.Equal("cpu", EngineSettings.Load(P, @"C:\log", C).Device);
    }

    [Fact]
    public void LoadLenient_BrokenFile_ReturnsValidKeysAndDefaults()
    {
        File.WriteAllText(P, "{\"Foo\":1,\"PythonPath\":\"X:\\\\py.exe\",\"Device\":\"cuda\"}");
        var s = EngineSettings.LoadLenient(P, @"C:\log", C);
        Assert.Equal(@"X:\py.exe", s.PythonPath);
        Assert.Equal("auto", s.Device);
        Assert.Equal(@"C:\log", s.LogDirectory);
    }

    [Fact]
    public void LoadLenient_MissingOrNotJson_ReturnsDefaults()
    {
        Assert.Equal(EngineSettings.DefaultPythonPath, EngineSettings.LoadLenient(P, @"C:\log", C).PythonPath);
        File.WriteAllText(P, "{ non json");
        Assert.Equal(EngineSettings.DefaultPythonPath, EngineSettings.LoadLenient(P, @"C:\log", C).PythonPath);
    }

    [Fact]
    public void Save_IsAtomicNoTmpLeftBehind()
    {
        EngineSettings.Save(P, C, None, "cpu");
        Assert.Equal([P], Directory.GetFiles(_dir));
    }

    [Fact]
    public void Save_InvalidValues_ThrowAndLeaveFileUntouched()
    {
        File.WriteAllText(P, "{\"Device\":\"cpu\"}");
        Assert.Throws<ArgumentException>(() => EngineSettings.Save(P, C, new Dictionary<string, string> { ["normale"] = "rmbg2" }, "cpu"));
        Assert.Throws<ArgumentException>(() => EngineSettings.Save(P, C, None, "cuda"));
        Assert.Throws<ArgumentException>(() => EngineSettings.Save(P, C, None, "cpu", menuIcons: "blu"));
        Assert.Equal("{\"Device\":\"cpu\"}", File.ReadAllText(P));
    }

    // ---- MenuIcons: colore delle icone del menu del tasto destro (Fase 3) ----

    [Fact]
    public void Load_MenuIcons_DefaultAuto()
    {
        Assert.Equal("auto", EngineSettings.Load(P, @"C:\log", C).MenuIcons);
        File.WriteAllText(P, "{\"Device\":\"cpu\"}");
        Assert.Equal("auto", EngineSettings.Load(P, @"C:\log", C).MenuIcons);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [InlineData("auto")]
    public void Load_MenuIcons_Reads(string value)
    {
        File.WriteAllText(P, "{\"MenuIcons\":\"" + value + "\"}");
        Assert.Equal(value, EngineSettings.Load(P, @"C:\log", C).MenuIcons);
    }

    [Fact]
    public void Load_MenuIcons_BadValue_Throws()
    {
        File.WriteAllText(P, "{\"MenuIcons\":\"blu\"}");
        var ex = Assert.Throws<SettingsFileException>(() => EngineSettings.Load(P, @"C:\log", C));
        Assert.Contains("blu", ex.LogText);
    }

    [Fact]
    public void LoadLenient_MenuIcons_BadValueIsAuto_KeepsTheRest()
    {
        File.WriteAllText(P, "{\"MenuIcons\":\"blu\",\"Device\":\"cpu\"}");
        var s = EngineSettings.LoadLenient(P, @"C:\log", C);
        Assert.Equal("auto", s.MenuIcons);
        Assert.Equal("cpu", s.Device);
    }

    [Fact]
    public void Save_MenuIcons_NullKeeps_ValueWrites_AutoRemoves()
    {
        File.WriteAllText(P, "{\"MenuIcons\":\"dark\"}");
        EngineSettings.Save(P, C, None, "cpu");
        Assert.Equal("dark", EngineSettings.Load(P, @"C:\log", C).MenuIcons);

        EngineSettings.Save(P, C, None, "cpu", menuIcons: "light");
        Assert.Equal("light", JsonNode.Parse(File.ReadAllText(P))!["MenuIcons"]!.GetValue<string>());

        EngineSettings.Save(P, C, None, "cpu", menuIcons: "auto");
        Assert.Null(JsonNode.Parse(File.ReadAllText(P))!["MenuIcons"]);
        Assert.Equal("auto", EngineSettings.Load(P, @"C:\log", C).MenuIcons);
    }

    // ---- Fase 2e: i modelli ammessi vengono dal catalogo ----

    [Fact]
    public void ModelAddedToTheCatalog_IsAcceptedWithoutCode()
    {
        var c = Catalog.Parse(TestCatalog.Json(extraModels: """
            , { "chiave": "birefnet_nuovo", "nome": "Nuovo", "caricatore": "transformers_seg",
                "repo": "Org/Nuovo", "revisione": "5555555555555555555555555555555555555555", "nel_selettore": true }
            """));
        File.WriteAllText(P, "{\"Models\":{\"normale\":\"birefnet_nuovo\"}}");
        Assert.Equal("birefnet_nuovo", EngineSettings.Load(P, @"C:\log", c).ModelFor("normale"));
        Assert.Empty(EngineSettings.Load(P, @"C:\log", c).RetiredModels);
        // Con il catalogo di prima vale il predefinito, e la scelta torna da sola col catalogo nuovo.
        Assert.Equal("birefnet_matting", EngineSettings.Load(P, @"C:\log", C).ModelFor("normale"));
        Assert.Equal("birefnet_nuovo", EngineSettings.Load(P, @"C:\log", C).RetiredModels["normale"]);
        Assert.Equal("birefnet_matting", EngineSettings.LoadLenient(P, @"C:\log", C).ModelFor("normale"));
        EngineSettings.Save(P, c, new Dictionary<string, string> { ["normale"] = "birefnet_nuovo" }, "auto");
        Assert.Equal("birefnet_nuovo", EngineSettings.Load(P, @"C:\log", c).ModelFor("normale"));
    }

    [Fact]
    public void ModelOutOfTheSelector_IsNotAllowed()
    {
        File.WriteAllText(P, "{\"Models\":{\"veloce\":\"ben2\"}}");
        Assert.Equal("birefnet_lite", EngineSettings.Load(P, @"C:\log", C).ModelFor("veloce"));
        Assert.Throws<ArgumentException>(() => EngineSettings.Save(P, C, new Dictionary<string, string> { ["veloce"] = "ben2" }, "auto"));
    }

    [Fact]
    public void EmptyCatalog_NoModelIsAllowed_ButDefaultsStillLoad()
    {
        Assert.Equal("birefnet_lite", EngineSettings.Load(P, @"C:\log", Catalog.Empty).ModelFor("veloce"));
        File.WriteAllText(P, "{\"Models\":{\"veloce\":\"birefnet_matting\"}}");
        var s = EngineSettings.Load(P, @"C:\log", Catalog.Empty);
        Assert.Equal("birefnet_lite", s.ModelFor("veloce"));
        Assert.Equal("birefnet_matting", s.RetiredModels["veloce"]);
    }

    // ---- CatalogUrl ----

    [Fact]
    public void Load_CatalogUrl_DefaultIsTheProjectCatalog()
    {
        Assert.Equal(EngineSettings.DefaultCatalogUrl, EngineSettings.Load(P, @"C:\log", C).CatalogUrl);
        File.WriteAllText(P, "{\"Device\":\"cpu\"}");
        Assert.Equal(EngineSettings.DefaultCatalogUrl, EngineSettings.Load(P, @"C:\log", C).CatalogUrl);
        Assert.Equal(EngineSettings.DefaultCatalogUrl, EngineSettings.LoadLenient(P, @"C:\log", C).CatalogUrl);
        Assert.True(EngineSettings.IsCatalogUrlValue(EngineSettings.DefaultCatalogUrl));
        File.Delete(P);
        Assert.Null(EngineSettings.Load(P, @"C:\log", C).CatalogPath);
    }

    [Theory]
    [InlineData("https://example.com/removebg/catalogo.json")]
    [InlineData("file:///C:/Temp/catalogo.json")]
    [InlineData("")]
    public void Load_CatalogUrl_Reads(string url)
    {
        File.WriteAllText(P, new JsonObject { ["CatalogUrl"] = url }.ToJsonString());
        Assert.Equal(url, EngineSettings.Load(P, @"C:\log", C).CatalogUrl);
        Assert.Equal(url, EngineSettings.LoadLenient(P, @"C:\log", C).CatalogUrl);
    }

    [Theory]
    [InlineData("http://example.com/catalogo.json")]   // niente http in chiaro
    [InlineData("ftp://example.com/catalogo.json")]
    [InlineData("catalogo.json")]
    public void Load_CatalogUrl_BadValue_ThrowsStrict_IsDefaultLenient(string url)
    {
        File.WriteAllText(P, new JsonObject { ["CatalogUrl"] = url, ["Device"] = "cpu" }.ToJsonString());
        var ex = Assert.Throws<SettingsFileException>(() => EngineSettings.Load(P, @"C:\log", C));
        Assert.Contains("CatalogUrl", ex.LogText);
        var s = EngineSettings.LoadLenient(P, @"C:\log", C);
        Assert.Equal(EngineSettings.DefaultCatalogUrl, s.CatalogUrl);
        Assert.Equal("cpu", s.Device);
    }

    [Fact]
    public void Save_KeepsCatalogUrl_AndDropsABadOne()
    {
        File.WriteAllText(P, "{\"CatalogUrl\":\"https://example.com/c.json\"}");
        EngineSettings.Save(P, C, None, "cpu");
        Assert.Equal("https://example.com/c.json", EngineSettings.Load(P, @"C:\log", C).CatalogUrl);
        File.WriteAllText(P, "{\"CatalogUrl\":\"ftp://x\"}");
        EngineSettings.Save(P, C, None, "cpu");
        Assert.Null(JsonNode.Parse(File.ReadAllText(P))!["CatalogUrl"]);
    }
}

public sealed class EngineArgumentsTests : IDisposable
{
    private readonly string _logDir = Path.Combine(Path.GetTempPath(), "rb-args-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_logDir, true); } catch (IOException) { }
    }

    // Gli argomenti che il motore ha ricevuto, letti dal suo log (il finto li scrive su stderr).
    private async Task<string> ArgvFor(string preset, Dictionary<string, string> models, string device)
    {
        var settings = TestEngine.Settings("ok", _logDir) with { Models = models, Device = device };
        var runner = EngineRunner.Start(settings, preset, ["a.jpg"], _ => { });
        var exit = await runner.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        return File.ReadAllLines(exit.LogPath).Single(l => l.StartsWith("fake engine: argv "));
    }

    [Fact]
    public async Task Defaults_PassNoModelNorDevice()
    {
        var argv = await ArgvFor("normale", [], "auto");
        Assert.DoesNotContain("--model", argv);
        Assert.DoesNotContain("--device", argv);
    }

    [Fact]
    public async Task ChangedModelOfThisPreset_PassesModel()
    {
        var argv = await ArgvFor("normale", new() { ["normale"] = "birefnet_hr_matting" }, "auto");
        Assert.Contains("--model birefnet_hr_matting", argv);
        Assert.DoesNotContain("--device", argv);
    }

    [Fact]
    public async Task ModelOfAnotherPreset_IsNotPassed()
    {
        var argv = await ArgvFor("veloce", new() { ["normale"] = "birefnet_matting" }, "auto");
        Assert.DoesNotContain("--model", argv);
    }

    [Fact]
    public async Task ModelEqualToDefault_IsNotPassed()
    {
        var argv = await ArgvFor("normale", new() { ["normale"] = "birefnet_matting" }, "auto");
        Assert.DoesNotContain("--model", argv);
    }

    [Fact]
    public async Task CpuDevice_PassesDeviceCpu()
    {
        var argv = await ArgvFor("normale", [], "cpu");
        Assert.Contains("--device cpu", argv);
        Assert.DoesNotContain("--model", argv);
    }

    [Fact]
    public async Task CatalogPath_PassesCatalogo_OnlyWhenSet()
    {
        // Il catalogo scaricato si passa al motore; con quello incluso (null) niente argomento:
        // il motore legge il suo, e un motore precedente alla Fase 2e non riceve opzioni che non conosce.
        Assert.DoesNotContain("--catalogo", await ArgvFor("normale", [], "auto"));
        var path = Path.Combine(Path.GetTempPath(), "catalogo prova.json");
        var settings = TestEngine.Settings("ok", _logDir) with { CatalogPath = path };
        var runner = EngineRunner.Start(settings, "normale", ["a.jpg"], _ => { });
        var exit = await runner.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("--catalogo " + path, File.ReadAllLines(exit.LogPath).Single(l => l.StartsWith("fake engine: argv ")));
    }

    [Fact]
    public async Task ModelAndCpu_PassBoth()
    {
        var argv = await ArgvFor("massima", new() { ["massima"] = "birefnet_matting" }, "cpu");
        Assert.Contains("--model birefnet_matting", argv);
        Assert.Contains("--device cpu", argv);
        Assert.Contains("--preset massima", argv);
    }
}
