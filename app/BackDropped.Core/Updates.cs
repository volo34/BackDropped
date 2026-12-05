using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Win32;
using static BackDropped.Core.Lang;

namespace BackDropped.Core;

/// <summary>La versione dell'app: quella dell'assembly (la build la imposta dal tag vX.Y.Z).</summary>
public static class AppVersion
{
    public static Version Current { get; } = Parse(
        (Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly)
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>«1.2.3+abcdef0» (il commit lo aggiunge l'SDK) → 1.2.3; illeggibile → 0.0.0.</summary>
    public static Version Parse(string? informational)
    {
        var text = (informational ?? "").Split('+', '-')[0];
        return Version.TryParse(text, out var v) ? Normalize(v) : new Version(0, 0, 0);
    }

    internal static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    public static string Text => Current.ToString(3);
}

public enum UpdateOutcome
{
    /// <summary>Indirizzo vuoto o controllo spento: nessuna connessione.</summary>
    Disabled,
    UpToDate,
    NewVersion,
    /// <summary>Rete, risposta illeggibile, versione non valida: nessun avviso, solo il log. (404 = nessuna release: UpToDate.)</summary>
    Failed,
}

/// <summary>L'ultima versione pubblicata. Url null se la pagina non e' https (niente link).</summary>
public sealed record ReleaseInfo(Version Version, string? Url);

public sealed record UpdateCheckResult(UpdateOutcome Outcome, ReleaseInfo? Latest, string Message);

public static class UpdateTexts
{
    public static string Available(ReleaseInfo release) => T($"Versione {release.Version.ToString(3)} disponibile", $"Version {release.Version.ToString(3)} available");
}

/// <summary>
/// «Versione X disponibile» (Fase 5): chiede a GitHub Releases l'ultima versione al piu' una
/// volta al giorno (dopo un errore, un'ora), e la ricorda in %LOCALAPPDATA%\BackDropped cosi'
/// l'avviso resta anche senza rete. Solo un avviso: non scarica niente. Indirizzo vuoto o controllo
/// spento = nessuna connessione. Non lancia mai.
/// </summary>
public sealed class UpdateChecker(string apiUrl, string stateDirectory, Func<Uri, CancellationToken, Task<string>> fetch,
    Func<DateTimeOffset> now)
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    public static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);
    private const string StateFile = "ultima-versione.json";
    private const int MaxBytes = 1024 * 1024;

    private static readonly HttpClient Http = CreateClient();
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public UpdateChecker(string stateDirectory) : this(AppIdentity.LatestReleaseApiUrl, stateDirectory, DefaultFetchAsync, () => DateTimeOffset.Now) { }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        // GitHub rifiuta le richieste senza User-Agent: un nome generico, nessun dato dell'utente.
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"{AppIdentity.Id}/{AppVersion.Text}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static async Task<string> DefaultFetchAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("solo https");
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxBytes) throw new IOException("risposta troppo grande");
        var text = await response.Content.ReadAsStringAsync(ct);
        return text.Length > MaxBytes ? throw new IOException("risposta troppo grande") : text;
    }

    /// <summary>«v1.2.3» o «1.2.3» → 1.2.3; le pre-release («-rc1») e il resto → null.</summary>
    public static Version? ParseTag(string? tag)
    {
        var text = (tag ?? "").Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        if (text.Length == 0 || text.Any(c => !(char.IsAsciiDigit(c) || c == '.'))) return null;
        return Version.TryParse(text, out var v) ? AppVersion.Normalize(v) : null;
    }

    public async Task<UpdateCheckResult> CheckAsync(Version current, bool enabled, CancellationToken ct = default)
    {
        if (!enabled || string.IsNullOrWhiteSpace(apiUrl))
            return new UpdateCheckResult(UpdateOutcome.Disabled, null, "Controllo delle versioni non attivo.");
        await Gate.WaitAsync(ct);
        try
        {
            var state = ReadState();
            var at = now();
            if (state is not null && at - state.Checked < (state.Failed ? RetryInterval : Interval) && at >= state.Checked)
            {
                if (state.Failed) return new UpdateCheckResult(UpdateOutcome.Failed, null, "Controllo delle versioni non ancora dovuto.");
                return Compare(current, state.Latest, "Ultima versione controllata da poco");
            }

            ReleaseInfo? latest;
            try
            {
                latest = ParseRelease(await fetch(new Uri(apiUrl), ct));
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // 404: repository non ancora pubblico o nessuna release. Non e' un guasto: nessuna
                // versione nuova, se ne riparla fra un giorno. Al piu' una riga nel log.
                WriteState(new State(at, false, null));
                return new UpdateCheckResult(UpdateOutcome.UpToDate, null, "Controllo delle versioni: nessuna release pubblicata (404), l'app è aggiornata.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                WriteState(new State(at, true, null));
                return new UpdateCheckResult(UpdateOutcome.Failed, null, $"Controllo delle versioni non riuscito: {ex.Message}");
            }
            if (latest is null)
            {
                WriteState(new State(at, true, null));
                return new UpdateCheckResult(UpdateOutcome.Failed, null, "Controllo delle versioni: risposta senza una versione pubblicata valida.");
            }
            WriteState(new State(at, false, latest));
            return Compare(current, latest, "Ultima versione pubblicata");
        }
        finally
        {
            Gate.Release();
        }
    }

    private static UpdateCheckResult Compare(Version current, ReleaseInfo? latest, string what) =>
        latest is not null && latest.Version > AppVersion.Normalize(current)
            ? new UpdateCheckResult(UpdateOutcome.NewVersion, latest, $"{what}: {latest.Version.ToString(3)} (in uso {current.ToString(3)}).")
            : new UpdateCheckResult(UpdateOutcome.UpToDate, latest, $"{what}: {latest?.Version.ToString(3) ?? "nessuna"}, l'app è aggiornata.");

    private static ReleaseInfo? ParseRelease(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (Flag(r, "draft") || Flag(r, "prerelease")) return null;
            if (!r.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) return null;
            if (ParseTag(tag.GetString()) is not { } version) return null;
            var url = r.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? HttpsPage(u.GetString()) : null;
            return new ReleaseInfo(version, url);
        }
        catch (JsonException)
        {
            return null;
        }

        static bool Flag(JsonElement r, string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    }

    /// <summary>La pagina della release solo se e' un indirizzo https assoluto (la pagina Impostazioni ne fa un link); altrimenti null.</summary>
    private static string? HttpsPage(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var page) && page.Scheme == Uri.UriSchemeHttps ? page.AbsoluteUri : null;

    private sealed record State(DateTimeOffset Checked, bool Failed, ReleaseInfo? Latest);

    private State? ReadState()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(stateDirectory, StateFile)));
            var r = doc.RootElement;
            var at = DateTimeOffset.Parse(r.GetProperty("controllato").GetString()!, CultureInfo.InvariantCulture);
            var failed = r.GetProperty("fallito").GetBoolean();
            ReleaseInfo? latest = null;
            if (r.TryGetProperty("versione", out var v) && v.ValueKind == JsonValueKind.String && ParseTag(v.GetString()) is { } version)
                // Il file si puo' modificare a mano o rompere: la pagina passa lo stesso controllo della risposta di GitHub.
                latest = new ReleaseInfo(version, r.TryGetProperty("pagina", out var p) && p.ValueKind == JsonValueKind.String ? HttpsPage(p.GetString()) : null);
            return new State(at, failed, latest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException
            or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private void WriteState(State state)
    {
        try
        {
            Directory.CreateDirectory(stateDirectory);
            var json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["controllato"] = state.Checked.ToString("o", CultureInfo.InvariantCulture),
                ["fallito"] = state.Failed,
                ["versione"] = state.Latest?.Version.ToString(3),
                ["pagina"] = state.Latest?.Url,
            });
            var path = Path.Combine(stateDirectory, StateFile);
            File.WriteAllText(path + ".tmp", json);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Senza memoria si ricontrolla al prossimo avvio: non e' un errore.
        }
    }
}

/// <summary>
/// La richiesta del supporto NVIDIA lasciata dall'installer: HKCU\Software\BackDropped,
/// valore DWORD SupportoNvidiaRichiesto = 1. Al primo avvio l'app la prende (e la azzera) e avvia l'installazione.
/// </summary>
public static class NvidiaRequest
{
    public const string ValueName = "SupportoNvidiaRichiesto";

    /// <summary>Vero se il valore era 1; in quel caso lo porta a 0. Non lancia per chiave o valore mancanti.</summary>
    public static bool Take(RegistryKey hive, string keyPath = AppIdentity.RegistryKeyPath)
    {
        using var key = hive.OpenSubKey(keyPath, writable: true);
        if (key?.GetValue(ValueName) is not int value || value != 1) return false;
        key.SetValue(ValueName, 0, RegistryValueKind.DWord);
        return true;
    }
}

public sealed record CleanupResult(bool Complete, IReadOnlyList<string> Remaining);

/// <summary>
/// Registro delle revisioni dei modelli scaricate dall'app (modelli-scaricati.json nei dati dell'app). Lo
/// scrive <see cref="ModelManager"/> quando il motore conferma un download o una rimozione; lo legge
/// <c>--disinstalla-dati --con-modelli</c>, che toglie solo queste revisioni (anche di cataloghi precedenti)
/// e mai quelle dei cataloghi che non ci sono: una revisione che era gia' nella cache condivisa di un altro
/// programma non entra nel registro. Best effort: un file che non si legge o non si scrive vale come vuoto
/// (nessun modello tolto), mai un errore per l'utente.
/// </summary>
public static class DownloadedModels
{
    public const string FileName = "modelli-scaricati.json";

    private static readonly object Gate = new();

    private sealed record Item(string Repo, string Revision);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string PathIn(string dataDirectory) => Path.Combine(dataDirectory, FileName);

    public static IReadOnlyList<(string Repo, string Revision)> Load(string path)
    {
        lock (Gate) return Read(path).Select(i => (i.Repo, i.Revision)).ToList();
    }

    public static void Add(string path, string repo, string revision) =>
        Update(path, items => { if (!items.Contains(new Item(repo, revision))) items.Add(new Item(repo, revision)); });

    public static void Remove(string path, string repo, string revision) =>
        Update(path, items => items.Remove(new Item(repo, revision)));

    private static void Update(string path, Action<List<Item>> change)
    {
        lock (Gate)
        {
            try
            {
                var items = Read(path);
                change(items);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(items, Options));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static List<Item> Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return [];
            var items = JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(path), Options) ?? [];
            return items.Where(i => i is { Repo: not null, Revision: not null }).Distinct().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }
}

/// <summary>
/// <c>BackDropped.exe --disinstalla-dati [--con-modelli]</c> (contratto della Fase 5): lo lancia la
/// disinstallazione solo se l'utente lo sceglie. Toglie %LOCALAPPDATA%\BackDropped (impostazioni,
/// log, catalogo scaricato, copie dell'estensione) e, con --con-modelli, dalla cache di HuggingFace
/// le sole revisioni del registro <see cref="DownloadedModels"/> (scaricate dall'app). Best effort: un file aperto (una DLL dell'estensione
/// ancora caricata da Esplora risorse) resta e lo dice il risultato.
/// </summary>
public static class DataCleanup
{
    public const string Option = "--disinstalla-dati";
    public const string ModelsOption = "--con-modelli";

    public static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count >= 1 && args[0] == Option && args.Skip(1).All(a => a == ModelsOption) && args.Count <= 2;

    public static bool WithModels(IReadOnlyList<string> args) => args.Contains(ModelsOption);

    /// <summary>Come huggingface_hub (e removebg/catalogo.py): HF_HUB_CACHE, HUGGINGFACE_HUB_CACHE, HF_HOME\hub, ~\.cache\huggingface\hub.</summary>
    public static string HubCache(Func<string, string?> env, string userProfile)
    {
        foreach (var name in new[] { "HF_HUB_CACHE", "HUGGINGFACE_HUB_CACHE" })
            if (env(name) is { Length: > 0 } dir) return dir;
        if (env("HF_HOME") is { Length: > 0 } home) return Path.Combine(home, "hub");
        return Path.Combine(userProfile, ".cache", "huggingface", "hub");
    }

    /// <summary>
    /// Null se <paramref name="dataDirectory"/> e' proprio la cartella dei dati dell'app: un percorso completo
    /// <c>&lt;localAppData&gt;\BackDropped</c>, con <paramref name="localAppData"/> anch'esso completo. Altrimenti
    /// il motivo, per stderr (finisce nel log della disinstallazione). Una cartella di
    /// sistema non trovata («») darebbe un percorso relativo, risolto contro la cartella corrente.
    /// </summary>
    public static string? CheckDataDirectory(string dataDirectory, string localAppData)
    {
        if (string.IsNullOrEmpty(localAppData) || !Path.IsPathFullyQualified(localAppData))
            return $"cartella LocalApplicationData non valida («{localAppData}»)";
        if (string.IsNullOrEmpty(dataDirectory) || !Path.IsPathFullyQualified(dataDirectory))
            return $"la cartella dei dati non è un percorso completo («{dataDirectory}»)";
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localAppData));
        if (!string.Equals(Path.GetFileName(dir), AppIdentity.Id, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetDirectoryName(dir), parent, StringComparison.OrdinalIgnoreCase))
            return $"la cartella dei dati «{dir}» non è {Path.Combine(parent, AppIdentity.Id)}";
        return null;
    }

    /// <summary>
    /// Prima controlla la cartella dei dati (<see cref="CheckDataDirectory"/>): se non e' quella giusta non tocca
    /// niente, nemmeno la cache dei modelli, e lancia <see cref="InvalidOperationException"/>.
    /// Dei modelli si tolgono solo le revisioni date, quelle del registro (vedi <see cref="RemoveRevision"/>): la cache puo'
    /// essere condivisa con altri programmi (HF_HOME) che usano altre revisioni dello stesso repository.
    /// </summary>
    public static CleanupResult Run(string dataDirectory, string localAppData, string? hubCache,
        IEnumerable<(string Repo, string Revision)> models)
    {
        if (CheckDataDirectory(dataDirectory, localAppData) is { } problem)
            throw new InvalidOperationException($"niente cancellato: {problem}");
        var remaining = new List<string>();
        if (hubCache is not null)
        {
            var cache = Path.GetFullPath(hubCache);
            foreach (var (repo, revision) in models.Distinct())
            {
                // Solo «proprietario/nome», e la cartella deve stare proprio dentro la cache.
                var parts = repo.Split('/');
                if (parts.Length != 2 || parts.Any(p => p.Length == 0 || p is "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                    continue;
                // Solo un hash di commit: niente nomi di cartella inventati sotto snapshots\.
                if (revision is null || revision.Length != 40 || !revision.All(char.IsAsciiHexDigitLower))
                    continue;
                var dir = Path.GetFullPath(Path.Combine(cache, $"models--{parts[0]}--{parts[1]}"));
                if (!string.Equals(Path.GetDirectoryName(dir), cache.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                    continue;
                RemoveRevision(dir, revision, Path.Combine(cache, ".locks", Path.GetFileName(dir)), remaining);
            }
        }
        DeleteTree(dataDirectory, remaining);
        return new CleanupResult(remaining.Count == 0, remaining);
    }

    /// <summary>
    /// Come «rimuovi» del motore (huggingface_hub delete_revisions): toglie snapshots\&lt;revisione&gt;, i suoi
    /// riferimenti in refs\ e i blob che nessun'altra snapshot usa. La cartella del repository (con i pezzi
    /// .incomplete) e i suoi lock se ne vanno solo se non resta nessuna snapshot. Un collegamento (giunzione,
    /// symlink) non si segue mai: una cartella del repository che e' un collegamento non si tocca.
    /// </summary>
    private static void RemoveRevision(string repoDir, string revision, string locksDir, List<string> remaining)
    {
        if (!Directory.Exists(repoDir) || IsLink(repoDir)) return;
        var snapshots = Path.Combine(repoDir, "snapshots");
        var blobs = Path.Combine(repoDir, "blobs");
        var target = Path.Combine(snapshots, revision);

        if (Directory.Exists(snapshots) && !IsLink(snapshots) && Directory.Exists(target))
        {
            var others = Directory.EnumerateDirectories(snapshots)
                .Where(d => !string.Equals(Path.GetFileName(d), revision, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var mine = ReferencedBlobs(target, blobs, strict: false)!;
            // Un'altra snapshot che non si legge del tutto (o e' un collegamento) potrebbe usare
            // qualunque blob: allora non se ne cancella nessuno, si toglie solo la snapshot nostra.
            var keepAll = false;
            foreach (var other in others)
            {
                if (ReferencedBlobs(other, blobs, strict: true) is { } used) mine.ExceptWith(used);
                else { keepAll = true; break; }
            }
            DeleteTree(target, remaining);
            if (!keepAll && !IsLink(blobs))
            {
                foreach (var blob in mine)
                    DeleteFile(Path.Combine(blobs, blob), remaining);
            }
        }

        // I riferimenti (refs\main, ...) che puntano alla revisione tolta.
        var refs = Path.Combine(repoDir, "refs");
        if (Directory.Exists(refs) && !IsLink(refs))
        {
            foreach (var file in Directory.EnumerateFiles(refs, "*", SearchOption.TopDirectoryOnly))
            {
                string content;
                try { content = File.ReadAllText(file).Trim(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (string.Equals(content, revision, StringComparison.OrdinalIgnoreCase)) DeleteFile(file, remaining);
            }
        }

        // Nessun'altra snapshot: il repository non serve piu' a nessuno.
        if (!Directory.Exists(snapshots) || IsLink(snapshots) || !Directory.EnumerateFileSystemEntries(snapshots).Any())
        {
            DeleteTree(repoDir, remaining);
            DeleteTree(locksDir, remaining);
        }
    }

    // I nomi dei blob a cui puntano i collegamenti di una snapshot. Dove i symlink non ci sono (Windows senza
    // modalita' sviluppatore) la snapshot contiene file veri e nessun blob: l'insieme resta vuoto.
    // strict: null appena una cartella e' un collegamento o non si legge (l'elenco sarebbe incompleto).
    private static HashSet<string>? ReferencedBlobs(string snapshot, string blobs, bool strict)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blobsFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(blobs));
        var pending = new Stack<string>([snapshot]);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            if (IsLink(dir))
            {
                if (strict) return null;
                continue;
            }
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (strict) return null;
                continue;
            }
            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo sub) { pending.Push(sub.FullName); continue; }
                if (entry.LinkTarget is not { } link) continue;
                var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(entry.FullName)!, link));
                if (string.Equals(Path.GetDirectoryName(resolved), blobsFull, StringComparison.OrdinalIgnoreCase))
                    found.Add(Path.GetFileName(resolved));
            }
        }
        return found;
    }

    private static bool IsLink(string path)
    {
        try { return new DirectoryInfo(path).Attributes is var a && (int)a != -1 && a.HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static void DeleteFile(string path, List<string> remaining)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return;
            info.Attributes = FileAttributes.Normal;
            info.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            remaining.Add(path);
        }
    }

    // File per file: cio' che non si cancella resta nell'elenco, il resto se ne va comunque. Un
    // collegamento (giunzione, symlink) si toglie come collegamento, mai seguito.
    private static void DeleteTree(string path, List<string> remaining)
    {
        if (!Directory.Exists(path)) return;
        var info = new DirectoryInfo(path);
        if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            IEnumerable<FileSystemInfo> entries;
            try { entries = info.EnumerateFileSystemInfos().ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { remaining.Add(path); return; }
            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo dir) { DeleteTree(dir.FullName, remaining); continue; }
                try
                {
                    entry.Attributes = FileAttributes.Normal;
                    entry.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    remaining.Add(entry.FullName);
                }
            }
        }
        try { Directory.Delete(path, recursive: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
