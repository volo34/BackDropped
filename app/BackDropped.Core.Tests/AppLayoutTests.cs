namespace BackDropped.Core.Tests;

public sealed class AppLayoutTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rb-layout-" + Guid.NewGuid().ToString("N"));
    private string LocalAppData => Path.Combine(_root, "LocalAppData");
    private string Programs => Path.Combine(_root, "Programs", AppIdentity.Id);
    private string AppDir => Path.Combine(Programs, "app");

    public AppLayoutTests()
    {
        Directory.CreateDirectory(AppDir);
        Directory.CreateDirectory(LocalAppData);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private void MakeInstalled()
    {
        var python = Path.Combine(Programs, "runtime", "python");
        Directory.CreateDirectory(python);
        File.WriteAllText(Path.Combine(python, "python.exe"), "");
    }

    // ---- identita' ----

    [Fact]
    public void Identity_IdAndDisplayName()
    {
        Assert.Equal("BackDropped", AppIdentity.Id);
        Assert.Equal("BackDropped", AppIdentity.DisplayName);
        Assert.Equal(@"Software\BackDropped", AppIdentity.RegistryKeyPath);
    }

    [Fact]
    public void Identity_ProjectFilesUseTheDisplayName()
    {
        // AssemblyTitle e Product dell'app e dell'estensione non possono leggere la costante:
        // un test li tiene uguali (cambiare nome = cambiare AppIdentity e questi file).
        var app = RepoFile("app", "BackDropped", "BackDropped.csproj");
        Assert.Contains($"<AssemblyTitle>{AppIdentity.DisplayName}</AssemblyTitle>", app);
        Assert.Contains($"<Product>{AppIdentity.DisplayName}</Product>", app);
        var ext = RepoFile("app", "BackDropped.ShellExtension", "BackDropped.ShellExtension.csproj");
        Assert.Contains($"<Product>{AppIdentity.DisplayName}</Product>", ext);
    }

    [Fact]
    public void Identity_DataDirectoriesUseTheId()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Equal(Path.Combine(local, AppIdentity.Id), AppLayout.DefaultDataDirectory);
        Assert.Equal(Path.Combine(local, AppIdentity.Id, "catalogo"), CatalogStore.DefaultDownloadedDirectory);
        Assert.Equal(Path.Combine(local, AppIdentity.Id, "shell"), ShellRegistration.DefaultCopiesDirectory);
    }

    // ---- sviluppo ----

    [Fact]
    public void Development_WithoutRuntime_EverythingNextToTheExe()
    {
        var layout = AppLayout.Detect(AppDir + Path.DirectorySeparatorChar, LocalAppData);
        Assert.False(layout.Installed);
        Assert.Equal(AppDir, layout.AppDirectory);
        Assert.Null(layout.RuntimeDirectory);
        Assert.Equal(Path.Combine(AppDir, "removebg.settings.json"), layout.SettingsPath);
        Assert.Equal(Path.Combine(AppDir, "logs"), layout.LogDirectory);
        Assert.Equal(AppDir, layout.WorkingDirectory);
        Assert.Null(layout.PythonPath);
        Assert.Equal(Path.Combine(LocalAppData, "BackDropped"), layout.DataDirectory);
    }

    [Fact]
    public void Development_Migration_DoesNothing()
    {
        File.WriteAllText(Path.Combine(AppDir, "removebg.settings.json"), "{}");
        var layout = AppLayout.Detect(AppDir, LocalAppData);
        Assert.False(layout.MigrateLegacySettings());
        Assert.False(Directory.Exists(layout.DataDirectory));
    }

    // ---- installata ----

    [Fact]
    public void Installed_RuntimeNextToTheAppFolder()
    {
        MakeInstalled();
        var layout = AppLayout.Detect(AppDir + Path.DirectorySeparatorChar, LocalAppData);
        Assert.True(layout.Installed);
        Assert.Equal(Programs, layout.InstallRoot);
        Assert.Equal(Path.Combine(Programs, "runtime"), layout.RuntimeDirectory);
        Assert.Equal(Path.Combine(Programs, "runtime", "python", "python.exe"), layout.PythonPath);
        Assert.Equal(Path.Combine(Programs, "engine"), layout.WorkingDirectory);
        Assert.Equal(Path.Combine(LocalAppData, "BackDropped", "impostazioni.json"), layout.SettingsPath);
        Assert.Equal(Path.Combine(LocalAppData, "BackDropped", "logs"), layout.LogDirectory);
    }

    [Fact]
    public void Installed_RuntimeFolderWithoutPython_IsDevelopment()
    {
        Directory.CreateDirectory(Path.Combine(Programs, "runtime", "python"));
        Assert.False(AppLayout.Detect(AppDir, LocalAppData).Installed);
    }

    [Fact]
    public void Installed_Migration_CopiesTheOldFileOnce()
    {
        MakeInstalled();
        var legacy = Path.Combine(AppDir, "removebg.settings.json");
        File.WriteAllText(legacy, "{\"Device\":\"cpu\"}");
        var layout = AppLayout.Detect(AppDir, LocalAppData);

        Assert.True(layout.MigrateLegacySettings());
        Assert.Equal("{\"Device\":\"cpu\"}", File.ReadAllText(layout.SettingsPath));
        // Il vecchio resta dov'e': si copia, non si sposta.
        Assert.True(File.Exists(legacy));

        // Mai sopra un file gia' presente.
        File.WriteAllText(legacy, "{\"Device\":\"auto\"}");
        Assert.False(layout.MigrateLegacySettings());
        Assert.Equal("{\"Device\":\"cpu\"}", File.ReadAllText(layout.SettingsPath));
    }

    [Fact]
    public void Installed_Migration_WithoutOldFile_DoesNothing()
    {
        MakeInstalled();
        var layout = AppLayout.Detect(AppDir, LocalAppData);
        Assert.False(layout.MigrateLegacySettings());
        Assert.False(File.Exists(layout.SettingsPath));
    }

    [Fact]
    public void SettingsPathFor_TheExtensionFindsTheSameFile()
    {
        // L'estensione conosce solo l'exe (AppPath della registrazione).
        Assert.Equal(Path.Combine(AppDir, "removebg.settings.json"),
            AppLayout.SettingsPathFor(Path.Combine(AppDir, "BackDropped.exe"), LocalAppData));
        MakeInstalled();
        Assert.Equal(Path.Combine(LocalAppData, "BackDropped", "impostazioni.json"),
            AppLayout.SettingsPathFor(Path.Combine(AppDir, "BackDropped.exe"), LocalAppData));
    }

    // ---- predefiniti del motore ----

    [Fact]
    public void EngineDefaults_Installed()
    {
        MakeInstalled();
        var d = EngineSettings.DefaultsFor(AppLayout.Detect(AppDir, LocalAppData));
        Assert.Equal(Path.Combine(Programs, "runtime", "python", "python.exe"), d.PythonPath);
        Assert.Equal(["-P", "-m", "removebg"], d.EngineArgs);
        Assert.Equal(Path.Combine(Programs, "engine"), d.WorkingDirectory);
        Assert.Equal(Path.Combine(LocalAppData, "BackDropped", "logs"), d.LogDirectory);
    }

    [Fact]
    public void EngineDefaults_Development_AsBefore()
    {
        var d = EngineSettings.DefaultsFor(AppLayout.Detect(AppDir, LocalAppData));
        Assert.Equal(EngineSettings.DefaultPythonPath, d.PythonPath);
        Assert.Equal(AppDir, d.WorkingDirectory);
        Assert.Equal(Path.Combine(AppDir, "logs"), d.LogDirectory);
    }

    [Fact]
    public void Load_WithLayoutDefaults_FileOverridesStillWin()
    {
        MakeInstalled();
        var layout = AppLayout.Detect(AppDir, LocalAppData);
        Directory.CreateDirectory(layout.DataDirectory);
        File.WriteAllText(layout.SettingsPath, "{\"PythonPath\":\"X:\\\\py.exe\"}");
        var s = EngineSettings.Load(layout.SettingsPath, EngineSettings.DefaultsFor(layout), TestCatalog.Default);
        Assert.Equal(@"X:\py.exe", s.PythonPath);
        Assert.Equal(Path.Combine(Programs, "engine"), s.WorkingDirectory);
        var lenient = EngineSettings.LoadLenient(layout.SettingsPath, EngineSettings.DefaultsFor(layout), TestCatalog.Default);
        Assert.Equal(@"X:\py.exe", lenient.PythonPath);
        Assert.Equal(layout.LogDirectory, lenient.LogDirectory);
    }

    // ---- cache di numba (pymatting): fuori dalla cartella del programma ----

    [Fact]
    public void NumbaCache_Installed_UnderTheDataDirectory()
    {
        MakeInstalled();
        var layout = AppLayout.Detect(AppDir, LocalAppData);
        Assert.Equal(Path.Combine(LocalAppData, "BackDropped", "cache", "numba"), layout.NumbaCacheDirectory);
        Assert.StartsWith(layout.DataDirectory + Path.DirectorySeparatorChar, layout.NumbaCacheDirectory);
        Assert.Equal(layout.NumbaCacheDirectory, EngineSettings.DefaultsFor(layout).NumbaCacheDirectory);
    }

    [Fact]
    public void NumbaCache_Development_Untouched()
    {
        var layout = AppLayout.Detect(AppDir, LocalAppData);
        Assert.Null(layout.NumbaCacheDirectory);
        Assert.Null(EngineSettings.DefaultsFor(layout).NumbaCacheDirectory);
    }

    [Fact]
    public void NumbaCache_SurvivesTheSettingsFile()
    {
        MakeInstalled();
        var layout = AppLayout.Detect(AppDir, LocalAppData);
        Directory.CreateDirectory(layout.DataDirectory);
        File.WriteAllText(layout.SettingsPath, "{\"Device\":\"cpu\"}");
        var defaults = EngineSettings.DefaultsFor(layout);
        Assert.Equal(layout.NumbaCacheDirectory, EngineSettings.Load(layout.SettingsPath, defaults, TestCatalog.Default).NumbaCacheDirectory);
        Assert.Equal(layout.NumbaCacheDirectory, EngineSettings.LoadLenient(layout.SettingsPath, defaults, TestCatalog.Default).NumbaCacheDirectory);
    }

    [Fact]
    public void NumbaCache_PassedToEngineProcessesOnlyWhenSet()
    {
        var dev = new EngineSettings("python.exe", [], "logs", ".");
        var psi = new System.Diagnostics.ProcessStartInfo("python.exe");
        psi.Environment.Remove("NUMBA_CACHE_DIR");
        EngineRunner.ApplyEnvironment(psi, dev);
        Assert.False(psi.Environment.ContainsKey("NUMBA_CACHE_DIR"));
        Assert.Equal("utf-8", psi.Environment["PYTHONIOENCODING"]);

        EngineRunner.ApplyEnvironment(psi, dev with { NumbaCacheDirectory = @"X:\cache\numba" });
        Assert.Equal(@"X:\cache\numba", psi.Environment["NUMBA_CACHE_DIR"]);
    }

    [Fact]
    public void EngineProcesses_AlwaysGetTheAppLanguage()
    {
        var settings = new EngineSettings("python.exe", [], "logs", ".");
        var psi = new System.Diagnostics.ProcessStartInfo("python.exe");
        // Una variabile diversa ereditata dall'ambiente non conta: vince la lingua dell'app.
        psi.Environment[Lang.OverrideVariable] = "en";
        EngineRunner.ApplyEnvironment(psi, settings);
        Assert.Equal("BACKDROPPED_LANG", Lang.OverrideVariable);
        Assert.Equal("it", psi.Environment["BACKDROPPED_LANG"]);

        using var english = Lang.Use(italian: false);
        EngineRunner.ApplyEnvironment(psi, settings);
        Assert.Equal("en", psi.Environment["BACKDROPPED_LANG"]);
    }

    [Fact]
    public void WithoutbgVariables_NotPassedToEngineProcesses()
    {
        var psi = new System.Diagnostics.ProcessStartInfo("python.exe");
        psi.Environment["WITHOUTBG_MODEL_PATH"] = @"X:\altro.onnx";
        psi.Environment["withoutbg_altro"] = "1";
        psi.Environment["PATH_WITHOUTBG_MODEL"] = "resta";
        EngineRunner.ApplyEnvironment(psi, new EngineSettings("python.exe", [], "logs", "."));
        Assert.False(psi.Environment.ContainsKey("WITHOUTBG_MODEL_PATH"));
        Assert.False(psi.Environment.ContainsKey("withoutbg_altro"));
        Assert.Equal("resta", psi.Environment["PATH_WITHOUTBG_MODEL"]);
    }

    internal static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "removebg", "presets.py")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }
}
