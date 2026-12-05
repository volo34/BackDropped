using System.Globalization;
using System.Text;

namespace BackDropped.Core;

public enum CatalogUpdateOutcome
{
    /// <summary>CatalogUrl vuoto: niente rete.</summary>
    Disabled,
    /// <summary>Controllato da poco (24 ore dopo un controllo riuscito, 1 ora dopo uno fallito).</summary>
    NotDue,
    Adopted,
    /// <summary>Il catalogo online non ha un «numero» piu' grande di quello in uso.</summary>
    UpToDate,
    /// <summary>Scaricato ma rifiutato: firma non valida, schema non supportato, modelli predefiniti mancanti, data nel futuro.</summary>
    Rejected,
    /// <summary>Non scaricato: rete, file assente, indirizzo non ammesso.</summary>
    Failed,
}

/// <summary>Esito di un controllo; il messaggio e' per il log, mai a schermo come errore.</summary>
public sealed record CatalogUpdateResult(CatalogUpdateOutcome Outcome, string Message);

/// <summary>
/// Aggiornamento del catalogo dei modelli da internet (spec Fase 2e §3). Scarica
/// <c>&lt;CatalogUrl&gt;</c> e la firma accanto (stesso percorso con «.sig»), verifica la firma con la
/// chiave pubblica inclusa nell'app e adotta il catalogo solo se: la firma e' valida, lo schema e'
/// supportato, i modelli predefiniti delle qualita' ci sono, «aggiornato» non e' oltre oggi + 2 giorni
/// e «numero» supera quello in uso (una copia vecchia firmata non torna mai indietro).
/// Solo https; file:// solo con l'interruttore di prova (variabile d'ambiente
/// <c>REMOVEBG_PROVA_CATALOGO_FILE=1</c>), mai percorsi di rete. Un controllo alla volta; il
/// prossimo dopo 24 ore se questo e' riuscito, dopo 1 ora se e' fallito (rete, CDN a meta').
/// Non lancia mai: qualunque problema lascia il catalogo di prima.
/// </summary>
public sealed class CatalogUpdater(CatalogStore store, Func<Uri, CancellationToken, Task<byte[]>> fetch, Func<DateTimeOffset> now,
    bool allowFileUrls)
{
    /// <summary>Il catalogo e' qualche KB: oltre questa misura non e' un catalogo.</summary>
    public const int MaxBytes = 1024 * 1024;

    public const string FileUrlSwitch = "REMOVEBG_PROVA_CATALOGO_FILE";

    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    public static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);
    public static readonly TimeSpan MaxFutureDate = TimeSpan.FromDays(2);

    private const string LastCheckFile = "ultimo-controllo.txt";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    // Il controllo all'avvio e «Controlla aggiornamenti» non devono mai scrivere insieme.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public CatalogUpdater(CatalogStore store)
        : this(store, DefaultFetchAsync, () => DateTimeOffset.Now, Environment.GetEnvironmentVariable(FileUrlSwitch) == "1") { }

    /// <summary>https con HttpClient, file:// dal disco (per le prove); sempre con il limite di misura.</summary>
    public static async Task<byte[]> DefaultFetchAsync(Uri uri, CancellationToken ct)
    {
        if (uri.IsFile)
        {
            var info = new FileInfo(uri.LocalPath);
            if (info.Length > MaxBytes) throw new IOException($"file troppo grande ({info.Length} byte)");
            return await File.ReadAllBytesAsync(info.FullName, ct);
        }
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxBytes) throw new IOException("file troppo grande");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, n);
            if (buffer.Length > MaxBytes) throw new IOException("file troppo grande");
        }
        return buffer.ToArray();
    }

    /// <summary>L'indirizzo della firma: lo stesso percorso con «.sig», query e frammento intatti.</summary>
    public static Uri SignatureUri(Uri catalog) => new UriBuilder(catalog) { Path = catalog.AbsolutePath + ".sig" }.Uri;

    public async Task<CatalogUpdateResult> CheckAsync(string catalogUrl, bool force, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(catalogUrl))
            return new(CatalogUpdateOutcome.Disabled, "Catalogo online disattivato (CatalogUrl vuoto).");
        if (!Uri.TryCreate(catalogUrl, UriKind.Absolute, out var uri) || uri.IsUnc
            || !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeFile && allowFileUrls))
            return new(CatalogUpdateOutcome.Failed, uri?.Scheme == Uri.UriSchemeFile && !uri.IsUnc
                ? $"Indirizzo del catalogo file:// ammesso solo per le prove ({FileUrlSwitch}=1): {catalogUrl}"
                : $"Indirizzo del catalogo non ammesso (solo https): {catalogUrl}");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && LastCheck() is { } last && now() - last.Time < (last.Ok ? Interval : RetryInterval) && now() >= last.Time)
                return new(CatalogUpdateOutcome.NotDue, $"Catalogo già controllato il {last.Time:yyyy-MM-dd HH:mm}.");
            var result = await CheckCore(catalogUrl, uri, ct).ConfigureAwait(false);
            RecordCheck(result.Outcome is CatalogUpdateOutcome.Adopted or CatalogUpdateOutcome.UpToDate);
            return result;
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<CatalogUpdateResult> CheckCore(string catalogUrl, Uri uri, CancellationToken ct)
    {
        byte[] data, sig;
        try
        {
            data = await fetch(uri, ct).ConfigureAwait(false);
            sig = await fetch(SignatureUri(uri), ct).ConfigureAwait(false);
            if (data.Length > MaxBytes || sig.Length > MaxBytes) throw new IOException("file troppo grande");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new(CatalogUpdateOutcome.Failed, $"Catalogo online non scaricato ({catalogUrl}): {ex.Message}");
        }

        string sigText;
        try { sigText = new UTF8Encoding(false, true).GetString(sig); }
        catch (DecoderFallbackException) { sigText = ""; }
        if (!CatalogSignature.Verify(data, sigText, store.PublicKeyPem))
            return new(CatalogUpdateOutcome.Rejected, $"Catalogo online rifiutato: firma non valida ({catalogUrl}).");

        Catalog catalog;
        try { catalog = Catalog.Parse(Encoding.UTF8.GetString(data)); }
        catch (CatalogException ex)
        {
            return new(CatalogUpdateOutcome.Rejected, $"Catalogo online rifiutato: {ex.Message}.");
        }
        if (catalog.MissingDefaults() is { Count: > 0 } missing)
            return new(CatalogUpdateOutcome.Rejected,
                $"Catalogo online rifiutato: mancano i modelli predefiniti delle qualità ({string.Join(", ", missing)}).");
        var today = DateOnly.FromDateTime(now().Date);
        if (catalog.Updated > today.AddDays((int)MaxFutureDate.TotalDays))
            return new(CatalogUpdateOutcome.Rejected,
                $"Catalogo online rifiutato: data «aggiornato» nel futuro ({catalog.Updated:yyyy-MM-dd}).");

        var current = store.Load();
        if (catalog.Number <= current.Catalog.Number)
            return new(CatalogUpdateOutcome.UpToDate,
                $"Catalogo online numero {catalog.Number}, non più nuovo di quello in uso (numero {current.Catalog.Number}): non adottato.");

        try
        {
            store.Adopt(data, sig, catalog.Number);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(CatalogUpdateOutcome.Failed, $"Catalogo online non salvato in {store.DownloadedDirectory}: {ex.Message}");
        }
        return new(CatalogUpdateOutcome.Adopted,
            $"Catalogo online numero {catalog.Number} del {catalog.Updated:yyyy-MM-dd} adottato ({catalog.Models.Count} modelli) da {catalogUrl}.");
    }

    private string LastCheckPath => Path.Combine(store.DownloadedDirectory, LastCheckFile);

    // "<ora ISO> ok|errore"
    private (DateTimeOffset Time, bool Ok)? LastCheck()
    {
        try
        {
            if (!File.Exists(LastCheckPath)) return null;
            var parts = File.ReadAllText(LastCheckPath).Trim().Split(' ');
            return DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                ? (t, parts.Length > 1 && parts[1] == "ok") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void RecordCheck(bool ok)
    {
        try
        {
            Directory.CreateDirectory(store.DownloadedDirectory);
            File.WriteAllText(LastCheckPath, $"{now().ToString("O", CultureInfo.InvariantCulture)} {(ok ? "ok" : "errore")}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
