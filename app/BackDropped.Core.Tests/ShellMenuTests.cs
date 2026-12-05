using System.Text;

namespace BackDropped.Core.Tests;

/// <summary>La logica pura del menu del tasto destro (Fase 3), compilata anche nell'estensione net48.</summary>
public sealed class ShellMenuTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rb-sm-" + Guid.NewGuid().ToString("N"));

    public ShellMenuTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private static bool NoDirs(string _) => false;

    // ---- quando compare ----

    [Theory]
    [InlineData(@"C:\f\a.jpg")]
    [InlineData(@"C:\f\a.JPEG")]
    [InlineData(@"C:\f\a.png")]
    [InlineData(@"C:\f\a.webp")]
    [InlineData(@"C:\f\a.Bmp")]
    [InlineData(@"C:\f\a.tif")]
    [InlineData(@"C:\f\a.TIFF")]
    [InlineData(@"C:\f\gatto d'estate perchè.jpg")]
    public void CanShow_SingleImage(string path) => Assert.True(ShellMenu.CanShow([path], NoDirs));

    [Fact]
    public void Extensions_AreTheSpecList() =>
        Assert.Equal([".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff"], ShellMenu.ImageExtensions);

    [Fact]
    public void CanShow_AllImages() =>
        Assert.True(ShellMenu.CanShow([@"C:\f\a.jpg", @"C:\f\b.png", @"C:\f\c.tiff"], NoDirs));

    [Theory]
    [InlineData(@"C:\f\note.txt")]
    [InlineData(@"C:\f\foto.heic")]
    [InlineData(@"C:\f\senza_estensione")]
    [InlineData(@"C:\f\finto.jpg.txt")]
    [InlineData(@"C:\f\.jpg\")]
    public void CanShow_OneNonImage_Hides(string other) =>
        Assert.False(ShellMenu.CanShow([@"C:\f\a.jpg", other], NoDirs));

    [Fact]
    public void CanShow_FolderNamedLikeAnImage_Hides() =>
        Assert.False(ShellMenu.CanShow([@"C:\f\a.jpg", @"C:\f\album.jpg"], p => p.EndsWith("album.jpg")));

    [Fact]
    public void CanShow_Empty_Hides() => Assert.False(ShellMenu.CanShow([], NoDirs));

    // ---- testi ----

    [Fact]
    public void Entries_ArePlainQualityLabels_WithoutModelName()
    {
        var e = ShellMenu.PresetEntries();
        Assert.Equal(["veloce", "normale", "massima"], e.Select(x => x.Preset));
        Assert.Equal(["Qualità bassa", "Qualità media", "Qualità alta"], e.Select(x => x.Text));
    }

    [Fact]
    public void FixedTexts()
    {
        Assert.Equal("Rimuovi sfondo", ShellMenu.ParentText);
        Assert.Equal("Impostazioni…", ShellMenu.SettingsText);
    }

    // ---- impostazioni: stessa lettura indulgente della pagina Impostazioni ----

    public static TheoryData<string> SettingsFiles => new()
    {
        "",
        "null",
        "[]",
        "{",
        "{}",
        "{\"Models\":{\"normale\":\"birefnet_matting\"}}",
        "{\"models\":{\"normale\":\"birefnet_matting\"},\"Device\":\"cpu\"}",
        "{\"Models\":{\"Normale\":\"birefnet_matting\"}}",
        "{\"Models\":{\"normale\":\"inesistente\",\"veloce\":\"birefnet_matting\"}}",
        "{\"Models\":{\"normale\":3}}",
        "{\"Models\":[\"normale\"]}",
        "{\"Models\":\"birefnet_matting\"}",
        "{\"Models\":{\"normale\":\"birefnet_matting\",\"normale\":\"birefnet_lite\"}}",
        "{\"Models\":{\"normale\":\"birefnet_matting\"},\"Models\":{\"veloce\":\"birefnet_matting\"}}",
        "{\"Models\":{\"normale\":\"birefnet_matting\"},\"models\":{\"veloce\":\"birefnet_matting\"}}",
        "{\"Models\":{\"normale\":\"nulla\"},\"models\":{\"veloce\":\"birefnet_matting\"}}",
        "{\"Models\":{},\"models\":{\"veloce\":\"birefnet_matting\"}}",
        "{\"Sconosciuta\":1,\"Models\":{\"massima\":\"birefnet_matting\"}}",
        "{\"Models\":{\"massima\":\"birefnet_matting\"},}",
        "// commento\n{\"Models\":{\"massima\":\"birefnet_matting\"}}",
        "{\"PythonPath\":\"C:\\\\py \\\"x\\\"\\u00e8\\/.exe\",\"EngineArgs\":[\"-P\",1.5e3,-2,true,false,null,{}],\"Models\":{\"veloce\":\"birefnet_hr_matting\"}}",
        "{\"Models\":{\"veloce\":\"birefnet_matting\"}} x",
        "{\"Models\":{\"veloce\":\"birefnet_matting\"}}  \r\n\t",
        "{\"Models\":{\"veloce\":\"ben\u0001\"}}",
        "{\"Models\":{\"veloce\":\"birefnet_matting\"},\"n\":01}",
        "{\"Models\":{\"veloce\":\"birefnet_matting\"},\"n\":-}",
        "{\"Models\":{\"veloce\":\"birefnet_matting\"},\"n\":1.}",
        "{\"Models\":{\"veloce\":\"birefnet_matting\"},\"s\":\"\\x\"}",
        "{\"Models\":{\"veloce\":\"birefnet_matting\"},\"b\":tru}",
        "{'Models':{'veloce':'birefnet_matting'}}",
        "\uFEFF{\"Models\":{\"veloce\":\"birefnet_matting\"}}",
        "{\"MenuIcons\":\"light\"}",
        // Modello ritirato (ben2) insieme a un MenuIcons valido: il menu legge comunque il colore.
        "{\"MenuIcons\":\"dark\",\"Models\":{\"veloce\":\"ben2\"}}",
        "{\"Models\":{\"normale\":\"ben2\"},\"MenuIcons\":\"light\"}",
        "{\"MenuIcons\":\"dark\",\"Models\":{\"veloce\":\"birefnet_matting\"}}",
        "{\"menuicons\":\"dark\"}",
        "{\"MenuIcons\":\"Light\"}",
        "{\"MenuIcons\":\"blu\",\"menuIcons\":\"dark\"}",
        "{\"MenuIcons\":3,\"MENUICONS\":\"light\"}",
        "{\"MenuIcons\":\"light\",\"MenuIcons\":\"dark\"}",
        "{\"MenuIcons\":\"auto\"}",
        "{\"MenuIcons\":null}",
        "{\"MenuIcons\":\"light\",\"Models\":{\"normale\":\"birefnet_matting\",\"normale\":\"birefnet_matting\"}}",
        // Fase 2e: la chiave nuova CatalogUrl (valida, vuota o rotta) non cambia il colore letto dal menu.
        "{\"CatalogUrl\":\"https://example.com/catalogo.json\",\"MenuIcons\":\"dark\"}",
        "{\"MenuIcons\":\"light\",\"CatalogUrl\":\"\"}",
        "{\"CatalogUrl\":\"ftp://x\",\"MenuIcons\":\"dark\"}",
        "{\"CatalogUrl\":{\"a\":[1,2]},\"MenuIcons\":\"light\"}",
    };

    [Theory]
    [MemberData(nameof(SettingsFiles))]
    public void ReadFile_MenuIcons_MatchesLoadLenient(string json)
    {
        var path = Path.Combine(_dir, "removebg.settings.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        var lenient = EngineSettings.LoadLenient(path, _dir, TestCatalog.Default);

        Assert.Equal(lenient.MenuIcons, ShellSettings.ReadFile(path).MenuIcons);
        Assert.Equal(lenient.MenuIcons, ShellSettings.Parse(File.ReadAllText(path)).MenuIcons);
    }

    [Fact]
    public void ReadFile_Missing_Auto() =>
        Assert.Equal("auto", ShellSettings.ReadFile(Path.Combine(_dir, "manca.json")).MenuIcons);

    [Fact]
    public void Parse_DeepNesting_AutoWithoutCrash() =>
        Assert.Equal("auto", ShellSettings.Parse(new string('[', 100_000)).MenuIcons);

    // ---- riga di comando ----

    [Theory]
    [InlineData(@"C:\a b\c.jpg", "\"C:\\a b\\c.jpg\"")]
    [InlineData(@"C:\gatto d'estate\perchè.jpg", "\"C:\\gatto d'estate\\perchè.jpg\"")]
    [InlineData(@"C:\x\", "\"C:\\x\\\\\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData(@"a\\""b", "\"a\\\\\\\\\\\"b\"")]
    [InlineData("", "\"\"")]
    public void Quote_RoundTripsThroughCommandLineToArgvW(string arg, string quoted)
    {
        Assert.Equal(quoted, ShellLaunch.Quote(arg));
        Assert.Equal(["x.exe", arg], CommandLine.Split("x.exe " + ShellLaunch.Quote(arg)));
    }

    [Fact]
    public void Plan_Short_PutsFilesOnTheCommandLine()
    {
        string[] files = [@"C:\f\a b.jpg", @"C:\f\gatto d'estate perchè.png"];
        var plan = ShellLaunch.Plan(@"C:\App\BackDropped.exe", "normale", files, @"C:\t\elenco.txt");

        Assert.Null(plan.ListContent);
        Assert.Equal(["--preset", "normale", .. files], CommandLine.Split("x.exe " + plan.Arguments).Skip(1));
        Assert.Equal(new LaunchRequest("normale", files).Files, CommandLine.Parse(CommandLine.Split("x.exe " + plan.Arguments).Skip(1).ToList()).Files);
    }

    [Fact]
    public void Plan_Long_WritesAListAndPassesInputFiles()
    {
        var files = Enumerable.Range(0, 60)
            .Select(i => Path.Combine(_dir, $"foto lunga d'estate perchè {i:D3} " + new string('x', 120) + ".jpg"))
            .ToArray();
        var list = Path.Combine(_dir, "elenco.txt");
        var plan = ShellLaunch.Plan(@"C:\App\BackDropped.exe", "massima", files, list);

        Assert.NotNull(plan.ListContent);
        Assert.Equal(["--preset", "massima", "--input-files", list], CommandLine.Split("x.exe " + plan.Arguments).Skip(1));
        File.WriteAllText(list, plan.ListContent, new UTF8Encoding(false));
        Assert.Equal(files, CommandLine.Parse(["--preset", "massima", "--input-files", list]).Files);
    }

    [Fact]
    public void Plan_Threshold_IsTheWholeCommandLineAt8000Chars()
    {
        const string exe = @"C:\App\BackDropped.exe";
        // "C:\App\BackDropped.exe" --preset veloce "C:\...x.jpg"
        var fixedPart = $"\"{exe}\" --preset veloce ".Length + 2; // + virgolette del file
        var fits = @"C:\" + new string('x', 8000 - fixedPart - 3 - 4) + ".jpg";
        Assert.Equal(8000, $"\"{exe}\" {ShellLaunch.Plan(exe, "veloce", [fits], "l").Arguments}".Length);
        Assert.Null(ShellLaunch.Plan(exe, "veloce", [fits], "l").ListContent);

        var over = @"C:\" + new string('x', 8000 - fixedPart - 3 - 4 + 1) + ".jpg";
        Assert.NotNull(ShellLaunch.Plan(exe, "veloce", [over], "l").ListContent);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"C:\f\a b.jpg")]
    [InlineData(@"C:\dir\")]
    [InlineData(@"C:\dir\\")]
    [InlineData("a\"b")]
    [InlineData(@"a\\""b")]
    [InlineData(@"\\server\share\""x\")]
    public void QuotedLength_IsTheLengthOfQuote(string arg) =>
        Assert.Equal(ShellLaunch.Quote(arg).Length, ShellLaunch.QuotedLength(arg));

    // Il piano di prima: la riga intera costruita e poi misurata.
    private static ShellLaunchPlan ReferencePlan(string exePath, string preset, IReadOnlyList<string> files, string listPath)
    {
        var head = "--preset " + preset;
        var direct = head + " " + string.Join(" ", files.Select(ShellLaunch.Quote));
        if (ShellLaunch.Quote(exePath).Length + 1 + direct.Length <= ShellLaunch.MaxCommandLineChars)
            return new ShellLaunchPlan(direct, null);
        var sb = new StringBuilder();
        foreach (var f in files) sb.Append(f).Append("\r\n");
        return new ShellLaunchPlan(head + " --input-files " + ShellLaunch.Quote(listPath), sb.ToString());
    }

    [Fact]
    public void Plan_SameAsBuildingTheWholeLine_ShortLongAndAtTheThreshold()
    {
        const string exe = @"C:\App\Back""Dropped\";
        List<string[]> cases =
        [
            [],
            [@"C:\f\a b.jpg"],
            [@"C:\f\a\", "x\"y", @"C:\f\b\\"],
            Enumerable.Range(0, 3000).Select(i => $@"C:\foto\{i}.jpg").ToArray(),
        ];
        // Intorno alla soglia, con barre e virgolette che cambiano la lunghezza quotata.
        for (var n = 7900; n < 8020; n++)
            cases.Add([@"C:\a\" + new string('x', n / 2), "b\\\"" + new string('y', n / 2 - 40) + "\\"]);
        foreach (var files in cases)
        {
            var expected = ReferencePlan(exe, "veloce", files, @"C:\t\l.txt");
            var plan = ShellLaunch.Plan(exe, "veloce", files, @"C:\t\l.txt");
            Assert.Equal(expected.Arguments, plan.Arguments);
            Assert.Equal(expected.ListContent, plan.ListContent);
        }
    }

    // ---- elenchi passati all'app ----

    [Fact]
    public void Handoff_NewListPath_IsInsideTheDirectory()
    {
        var a = ShellHandoff.NewListPath(_dir);
        var b = ShellHandoff.NewListPath(_dir);
        Assert.NotEqual(a, b);
        Assert.True(ShellHandoff.IsHandoffList(a, _dir));
        Assert.EndsWith(".txt", a);
    }

    [Theory]
    [InlineData(@"C:\altrove\shell-elenco-0123456789abcdef0123456789abcdef.txt")]
    [InlineData(@"sub\shell-elenco-0123456789abcdef0123456789abcdef.txt")]
    public void Handoff_IsHandoffList_OnlyOurDirectoryAndPrefix(string relativeOrOther)
    {
        var p = Path.IsPathRooted(relativeOrOther) ? relativeOrOther : Path.Combine(_dir, relativeOrOther);
        Assert.False(ShellHandoff.IsHandoffList(p, _dir));
        Assert.False(ShellHandoff.IsHandoffList(Path.Combine(_dir, "mio-elenco.txt"), _dir));
        Assert.False(ShellHandoff.IsHandoffList(Path.Combine(_dir, "shell-elenco-dell-utente.txt"), _dir));
        Assert.True(ShellHandoff.IsHandoffList(Path.Combine(_dir, "shell-elenco-0123456789abcdef0123456789abcdef.txt"), _dir));
    }

    [Fact]
    public void Handoff_DeleteListsIn_RemovesOnlyOurLists()
    {
        var ours = ShellHandoff.NewListPath(_dir);
        File.WriteAllText(ours, "x");
        var theirs = Path.Combine(_dir, "shell-elenco-dell-utente.txt");
        File.WriteAllText(theirs, "x");

        ShellHandoff.DeleteListsIn(["--preset", "veloce", "--input-files", ours], _dir);
        ShellHandoff.DeleteListsIn(["--preset", "veloce", "--input-files", theirs], _dir);
        ShellHandoff.DeleteListsIn(["--preset", "veloce", "--input-files"], _dir);

        Assert.False(File.Exists(ours));
        Assert.True(File.Exists(theirs));
    }

    [Fact]
    public void Handoff_SweepOld_RemovesOnlyOldLists()
    {
        var old = ShellHandoff.NewListPath(_dir);
        File.WriteAllText(old, "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        var fresh = ShellHandoff.NewListPath(_dir);
        File.WriteAllText(fresh, "x");

        ShellHandoff.SweepOld(_dir, TimeSpan.FromDays(1));

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
        ShellHandoff.SweepOld(Path.Combine(_dir, "manca"), TimeSpan.FromDays(1));
    }
}
