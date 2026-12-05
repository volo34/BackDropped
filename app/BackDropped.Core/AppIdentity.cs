// Compilato anche nell'estensione del menu (net48): solo API di .NET Framework, niente record.
using System;
using System.IO;

namespace BackDropped.Core;

/// <summary>
/// L'identita' dell'app, in un solo posto (Fase 5). <see cref="Id"/> e' il nome interno di cartelle,
/// registro e istanza singola; <see cref="DisplayName"/> quello che l'utente vede. Cambiare nome =
/// cambiare queste costanti (e AssemblyTitle/Product nei .csproj, tenuti uguali da un test).
/// </summary>
public static class AppIdentity
{
    public const string Id = "BackDropped";
    public const string DisplayName = "BackDropped";

    /// <summary>HKCU\Software\BackDropped: per esempio la richiesta del supporto NVIDIA scritta dall'installer.</summary>
    public const string RegistryKeyPath = @"Software\" + Id;

    /// <summary>Pagina del repository (riga «Codice sorgente» in Informazioni). Vuota = riga nascosta.</summary>
    public const string RepositoryUrl = "https://github.com/volo34/BackDropped";

    /// <summary>
    /// API dell'ultima versione pubblicata (GitHub Releases, «releases/latest»). Vuota = nessun
    /// controllo e nessuna connessione.
    /// </summary>
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/volo34/BackDropped/releases/latest";

    public const string License = "GPL-3.0";

    /// <summary>Chi l'ha fatta: il nome pubblico su GitHub, mai quello anagrafico.</summary>
    public const string AuthorName = "volo34";
    public const string AuthorUrl = "https://github.com/volo34";
}

/// <summary>
/// Dove stanno le cose (contratto della Fase 5). L'app e' «installata» se esiste
/// <c>&lt;cartella exe&gt;\..\runtime\python\python.exe</c>: allora Python e motore sono relativi
/// all'exe e impostazioni e log stanno in %LOCALAPPDATA%\BackDropped (la cartella del
/// programma la sostituisce un aggiornamento). Altrimenti e' una copia di sviluppo: tutto come
/// prima, impostazioni e log accanto all'exe.
/// </summary>
public sealed class AppLayout
{
    public const string LegacySettingsFileName = "removebg.settings.json";
    public const string SettingsFileName = "impostazioni.json";

    private AppLayout(bool installed, string appDirectory, string? installRoot, string dataDirectory)
    {
        Installed = installed;
        AppDirectory = appDirectory;
        InstallRoot = installRoot;
        DataDirectory = dataDirectory;
    }

    public bool Installed { get; }

    /// <summary>La cartella dell'exe, senza separatore finale.</summary>
    public string AppDirectory { get; }

    /// <summary>La cartella del programma installato (quella che contiene app\, runtime\, engine\); null in sviluppo.</summary>
    public string? InstallRoot { get; }

    /// <summary>%LOCALAPPDATA%\BackDropped: catalogo scaricato, copie dell'estensione, stato dei controlli.</summary>
    public string DataDirectory { get; }

    public string? RuntimeDirectory => InstallRoot is null ? null : Path.Combine(InstallRoot, "runtime");

    /// <summary>Il Python del runtime; null in sviluppo (vale quello di sviluppo di EngineSettings).</summary>
    public string? PythonPath => RuntimeDirectory is null ? null : PythonIn(RuntimeDirectory);

    public string WorkingDirectory => InstallRoot is null ? AppDirectory : Path.Combine(InstallRoot, "engine");

    public string SettingsPath => Installed
        ? Path.Combine(DataDirectory, SettingsFileName)
        : LegacySettingsPath;

    /// <summary>
    /// Dove numba (usato da pymatting con cache=True) scrive la sua cache: installata, sotto la cartella
    /// dei dati (la cartella del programma la sostituisce un aggiornamento e la disinstallazione la
    /// toglie; <c>--disinstalla-dati</c> toglie questa). Null in sviluppo: nulla cambia.
    /// </summary>
    public string? NumbaCacheDirectory => Installed ? Path.Combine(Path.Combine(DataDirectory, "cache"), "numba") : null;

    public string LogDirectory => Installed ? Path.Combine(DataDirectory, "logs") : Path.Combine(AppDirectory, "logs");

    public string LegacySettingsPath => Path.Combine(AppDirectory, LegacySettingsFileName);

    public static string DefaultDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppIdentity.Id);

    private static string PythonIn(string runtimeDirectory) => Path.Combine(runtimeDirectory, "python", "python.exe");

    /// <summary>localAppData null = quella dell'utente (i test passano una cartella temporanea).</summary>
    public static AppLayout Detect(string appDirectory, string? localAppData = null)
    {
        var app = Path.GetFullPath(appDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var data = localAppData is null ? DefaultDataDirectory : Path.Combine(localAppData, AppIdentity.Id);
        var root = Path.GetDirectoryName(app);
        var installed = root is not null && File.Exists(PythonIn(Path.Combine(root, "runtime")));
        return new AppLayout(installed, app, installed ? root : null, data);
    }

    /// <summary>Il file delle impostazioni dell'app il cui exe e' exePath (per l'estensione, che conosce solo AppPath).</summary>
    public static string SettingsPathFor(string exePath, string? localAppData = null) =>
        Detect(Path.GetDirectoryName(Path.GetFullPath(exePath)) ?? exePath, localAppData).SettingsPath;

    /// <summary>
    /// Installata: se accanto all'exe c'e' un removebg.settings.json e impostazioni.json non esiste
    /// ancora, lo copia (il vecchio resta). Vero se ha copiato. Gli errori del disco passano.
    /// </summary>
    public bool MigrateLegacySettings()
    {
        if (!Installed || !File.Exists(LegacySettingsPath) || File.Exists(SettingsPath)) return false;
        Directory.CreateDirectory(DataDirectory);
        File.Copy(LegacySettingsPath, SettingsPath, overwrite: false);
        return true;
    }
}
