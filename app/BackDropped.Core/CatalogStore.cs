using System.Text;

namespace BackDropped.Core;

/// <summary>
/// Il catalogo in uso. <see cref="Path"/> e' il file da cui e' stato letto (null se nessuno);
/// <see cref="PathForBatches"/> e' quello da passare con --catalogo all'elaborazione delle foto:
/// solo il catalogo scaricato, perche' quello incluso e' lo stesso che il motore legge da se'.
/// </summary>
public sealed record CatalogSelection(Catalog Catalog, string? Path, bool Downloaded)
{
    public string? PathForBatches => Downloaded ? Path : null;
}

/// <summary>
/// Dove stanno i cataloghi e quale vale (spec Fase 2e §3). Due fonti:
/// <list type="bullet">
/// <item>incluso: <c>&lt;cartella dell'exe&gt;\removebg\catalogo.json</c>, copiato dalla build (e dal
/// pacchetto) accanto all'app;</item>
/// <item>scaricato: in <c>%LOCALAPPDATA%\BackDropped\catalogo\</c> una cartella per catalogo
/// adottato (<c>v&lt;numero&gt;-&lt;id&gt;\catalogo.json</c> e <c>catalogo.json.sig</c>) e il file
/// <c>attuale.txt</c> col nome di quella in uso. La coppia catalogo+firma cambia tutta insieme con lo
/// spostamento atomico di attuale.txt, mai un file alla volta.</item>
/// </list>
/// Lo scaricato vale solo se la firma e' ancora valida (si riverifica a ogni lettura) e se il suo
/// «numero» supera quello dell'incluso: un'app aggiornata porta con se' un catalogo piu' recente.
/// </summary>
public sealed class CatalogStore(string includedPath, string downloadedDirectory, string publicKeyPem)
{
    public const string FileName = "catalogo.json";
    private const string PointerFile = "attuale.txt";

    public static string DefaultDownloadedDirectory { get; } = System.IO.Path.Combine(
        AppLayout.DefaultDataDirectory, "catalogo");

    /// <summary>Il catalogo incluso nella cartella di un'app (exe e removebg\ accanto).</summary>
    public static string IncludedPathIn(string appDirectory) => System.IO.Path.Combine(appDirectory, "removebg", FileName);

    public string IncludedPath { get; } = includedPath;
    public string DownloadedDirectory { get; } = downloadedDirectory;
    internal string PublicKeyPem { get; } = publicKeyPem;

    /// <summary>Il catalogo scaricato in uso (null se nessuno), secondo attuale.txt.</summary>
    public string? DownloadedPath
    {
        get
        {
            try
            {
                var pointer = System.IO.Path.Combine(DownloadedDirectory, PointerFile);
                if (!File.Exists(pointer)) return null;
                var name = File.ReadAllText(pointer).Trim();
                // Solo un nome di cartella semplice: attuale.txt non deve poter puntare altrove.
                if (name.Length == 0 || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.Contains(".."))
                    return null;
                return System.IO.Path.Combine(DownloadedDirectory, name, FileName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>Non lancia mai: un file rotto o non firmato vale come assente, con una riga nel log.</summary>
    public CatalogSelection Load(Action<string>? log = null)
    {
        var included = TryIncluded(log);
        var path = DownloadedPath;
        var downloaded = path is null ? null : TryDownloaded(path, log);
        if (downloaded is not null && (included is null || downloaded.Number > included.Number))
            return new CatalogSelection(downloaded, path, true);
        if (included is not null)
            return new CatalogSelection(included, IncludedPath, false);
        log?.Invoke($"Nessun catalogo dei modelli leggibile (incluso: {IncludedPath}; scaricato: {path ?? "nessuno"}).");
        return new CatalogSelection(Catalog.Empty, null, false);
    }

    /// <summary>
    /// Salva un catalogo gia' verificato: cartella nuova con dati e firma, poi attuale.txt spostato in
    /// modo atomico. Le cartelle vecchie restano (un motore o un comando in coda puo' puntarvi):
    /// le toglie <see cref="PruneOldVersions"/> all'avvio dell'app.
    /// </summary>
    public void Adopt(byte[] data, byte[] signature, int number)
    {
        Directory.CreateDirectory(DownloadedDirectory);
        var name = $"v{number}-{Guid.NewGuid().ToString("N")[..8]}";
        var folder = System.IO.Path.Combine(DownloadedDirectory, name);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(System.IO.Path.Combine(folder, FileName), data);
        File.WriteAllBytes(System.IO.Path.Combine(folder, FileName + ".sig"), signature);

        var pointer = System.IO.Path.Combine(DownloadedDirectory, PointerFile);
        var tmp = pointer + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, name);
        File.Move(tmp, pointer, overwrite: true);
    }

    /// <summary>
    /// Da chiamare solo all'avvio dell'app, prima che parta qualunque motore o comando: cancella le
    /// cartelle dei cataloghi adottati in passato, tranne quella in uso e la precedente (la piu' recente
    /// delle altre). Con l'adozione non si cancella nulla: un motore o un comando in coda puo' ancora
    /// puntare alla cartella vecchia con --catalogo. Non lancia mai.
    /// </summary>
    public void PruneOldVersions()
    {
        try
        {
            if (!Directory.Exists(DownloadedDirectory)) return;
            var current = DownloadedPath is { } p ? System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(p)) : null;
            var others = Directory.GetDirectories(DownloadedDirectory, "v*")
                .Where(d => !string.Equals(System.IO.Path.GetFileName(d), current, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(VersionNumber).ThenByDescending(Directory.GetCreationTimeUtc)
                .Skip(1); // la precedente
            foreach (var old in others)
            {
                try { Directory.Delete(old, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // «v<numero>-<id>» -> numero (0 se il nome non ha quella forma).
    private static int VersionNumber(string folder)
    {
        var name = System.IO.Path.GetFileName(folder);
        var dash = name.IndexOf('-');
        return dash > 1 && int.TryParse(name.AsSpan(1, dash - 1), out var n) ? n : 0;
    }

    private Catalog? TryIncluded(Action<string>? log)
    {
        try
        {
            return File.Exists(IncludedPath) ? Catalog.Load(IncludedPath) : null;
        }
        catch (Exception ex) when (ex is CatalogException or IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Catalogo incluso illeggibile ({IncludedPath}): {ex.Message}");
            return null;
        }
    }

    private Catalog? TryDownloaded(string path, Action<string>? log)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var data = File.ReadAllBytes(path);
            var sigPath = path + ".sig";
            if (!File.Exists(sigPath) || !CatalogSignature.Verify(data, File.ReadAllText(sigPath), PublicKeyPem))
            {
                log?.Invoke($"Catalogo scaricato ignorato: firma assente o non valida ({path}).");
                return null;
            }
            var catalog = Catalog.Parse(Encoding.UTF8.GetString(data));
            if (catalog.MissingDefaults() is { Count: > 0 } missing)
            {
                log?.Invoke($"Catalogo scaricato ignorato: mancano i modelli predefiniti {string.Join(", ", missing)}.");
                return null;
            }
            return catalog;
        }
        catch (Exception ex) when (ex is CatalogException or IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Catalogo scaricato illeggibile ({path}): {ex.Message}");
            return null;
        }
    }
}
