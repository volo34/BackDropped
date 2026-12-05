using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using static BackDropped.Core.Lang;

namespace BackDropped.Core;

/// <summary>
/// Le frasi della riparazione del Windows App Runtime (Fase 5c), in un posto solo: le mostra l'app
/// in dialoghi Win32 prima del bootstrap, quando WinUI non c'e' ancora.
/// </summary>
public static class RuntimeRepairTexts
{
    public static string Ask => T("Manca Windows App Runtime. Installarlo ora?", "Windows App Runtime is missing. Install it now?");
    public static string Install => T("Installa", "Install");
    public static string Close => T("Chiudi", "Close");
    public static string Cancel => T("Annulla", "Cancel");
    public static string Downloading => T("Download del componente…", "Downloading the component…");
    public static string Installing => T("Installazione del componente…", "Installing the component…");
    public static string NoNetwork => T("Serve una connessione a Internet.", "An internet connection is required.");
    public static string DownloadFailed => T("Download non riuscito. Riprova più tardi.", "Download failed. Try again later.");
    public static string InstallFailed => T("Installazione non riuscita. Dettagli nel log.", "Installation failed. See the log for details.");

    /// <summary>Il messaggio per un esito non riuscito; null per Installed e Cancelled (niente da dire).</summary>
    public static string? MessageFor(RepairOutcome outcome) => outcome switch
    {
        RepairOutcome.NoNetwork => NoNetwork,
        RepairOutcome.DownloadFailed => DownloadFailed,
        RepairOutcome.InstallFailed => InstallFailed,
        _ => null,
    };
}

public enum RepairOutcome { Installed, NoNetwork, DownloadFailed, InstallFailed, Cancelled }

public enum RepairStage { Downloading, Installing }

/// <summary>
/// L'installer del Windows App Runtime: URL con versione e sha256 di build\windows-app-runtime.json,
/// lo stesso file da cui li prende il Setup. Il .json e' incorporato nella DLL alla build
/// (EmbeddedResource nel .csproj): una fonte sola, niente costanti da tenere allineate a mano.
/// </summary>
public sealed record RuntimeInstallerInfo(string Version, Uri Url, string Sha256)
{
    public const string ResourceName = "windows-app-runtime.json";
    public const string FileName = "WindowsAppRuntimeInstall-x64.exe";

    private static readonly Lazy<RuntimeInstallerInfo> Embedded = new(() =>
    {
        using var stream = typeof(RuntimeInstallerInfo).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Risorsa {ResourceName} mancante nella DLL.");
        return Parse(stream);
    });

    /// <summary>Quello incorporato nella DLL (build\windows-app-runtime.json).</summary>
    public static RuntimeInstallerInfo Current => Embedded.Value;

    /// <summary>Legge versione, url e sha256; si ferma se l'URL non e' https o lo sha256 non e' esadecimale a 64 cifre.</summary>
    public static RuntimeInstallerInfo Parse(Stream json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var version = root.GetProperty("versione").GetString() ?? "";
        var url = new Uri(root.GetProperty("url").GetString() ?? "", UriKind.Absolute);
        var sha = (root.GetProperty("sha256").GetString() ?? "").ToLowerInvariant();
        if (url.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException($"URL del Windows App Runtime non https: {url}");
        if (sha.Length != 64 || !sha.All(Uri.IsHexDigit))
            throw new InvalidDataException($"sha256 del Windows App Runtime non valido: {sha}");
        return new RuntimeInstallerInfo(version, url, sha);
    }
}

/// <summary>
/// Scarica l'installer ufficiale del Windows App Runtime in una cartella temporanea dedicata, lo
/// apre in sola lettura con condivisione solo in lettura PRIMA di calcolare lo sha256 e lo tiene
/// aperto fino alla fine dell'installer (stessa difesa del Setup: nessuno puo' cambiarlo fra il
/// controllo e l'esecuzione), lo esegue con --quiet per l'utente corrente senza elevazione, poi
/// cancella la cartella. Nessuna libreria WinUI: gira prima del bootstrap.
/// </summary>
public sealed class RuntimeRepair
{
    /// <summary>Oltre questa misura il download si ferma (l'installer 2.7 e' ~120 MB).</summary>
    public const long MaxDownloadBytes = 512L * 1024 * 1024;

    /// <summary>Senza un byte per tanto tempo la rete si considera assente.</summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Tempo massimo dell'installer: di solito 1-10 s, anche su un PC lento non arriva a un minuto o
    /// due; dieci minuti lasciano un margine largo e impediscono l'attesa infinita (finestra senza
    /// Annulla, altre istanze ferme sul mutex) se l'installer si blocca.
    /// </summary>
    public static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(10);

    private readonly RuntimeInstallerInfo _info;
    private readonly string _tempRoot;
    private readonly HttpMessageHandler _handler;
    private readonly Func<string, CancellationToken, Task<int>> _runInstaller;
    private readonly Action<string> _log;
    private readonly TimeSpan _installTimeout;

    /// <param name="tempRoot">%LOCALAPPDATA%\BackDropped\cache\runtime-tmp: ogni tentativo usa una sottocartella sua.</param>
    /// <param name="handler">null = rete vera (i test passano un finto).</param>
    /// <param name="runInstaller">null = esegue davvero il file con --quiet; restituisce il codice d'uscita.</param>
    public RuntimeRepair(RuntimeInstallerInfo info, string tempRoot, Action<string> log,
        HttpMessageHandler? handler = null, Func<string, CancellationToken, Task<int>>? runInstaller = null,
        TimeSpan? installTimeout = null)
    {
        _installTimeout = installTimeout ?? InstallTimeout;
        _info = info;
        _tempRoot = tempRoot;
        _log = log;
        _handler = handler ?? new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(30),
            // Proxy aziendale con autenticazione integrata (NTLM/Negotiate): senza, 407.
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
        };
        _runInstaller = runInstaller ?? RunInstallerAsync;
    }

    public static string DefaultTempRoot(string dataDirectory) => Path.Combine(dataDirectory, "cache", "runtime-tmp");

    /// <param name="stage">Chiamato al cambio di fase.</param>
    /// <param name="percent">Avanzamento del download, 0-100 (se il server dice la misura).</param>
    public async Task<RepairOutcome> RunAsync(Action<RepairStage>? stage, Action<int>? percent, CancellationToken cancel)
    {
        CleanStale(_tempRoot, _log);
        var dir = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, RuntimeInstallerInfo.FileName);
        try
        {
            Directory.CreateDirectory(dir);
            stage?.Invoke(RepairStage.Downloading);
            _log($"Windows App Runtime {_info.Version}: download da {_info.Url}");
            try
            {
                await DownloadAsync(file, percent, cancel).ConfigureAwait(false);
            }
            catch (Exception) when (cancel.IsCancellationRequested)
            {
                _log("Download del Windows App Runtime annullato.");
                return RepairOutcome.Cancelled;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
                                           or TimeoutException or SocketException or InvalidDataException
                                           or UnauthorizedAccessException)
            {
                var outcome = ClassifyDownloadError(ex);
                _log($"Download del Windows App Runtime non riuscito ({outcome}) da {_info.Url}: {ex}");
                return outcome;
            }

            // Aperto e bloccato prima dello sha256, chiuso solo dopo l'installer.
            using var locked = OpenVerified(file, _info.Sha256, out var actual);
            if (locked is null)
            {
                _log($"Windows App Runtime scaricato con sha256 {actual}, atteso {_info.Sha256} ({_info.Url}): non eseguito.");
                return RepairOutcome.DownloadFailed;
            }
            _log($"sha256 verificato ({actual}).");

            // Annulla arrivato a download appena finito: l'installer non parte.
            if (cancel.IsCancellationRequested)
            {
                _log("Installazione del Windows App Runtime annullata prima dell'avvio.");
                return RepairOutcome.Cancelled;
            }

            stage?.Invoke(RepairStage.Installing);
            int code;
            using var installLimit = new CancellationTokenSource(_installTimeout);
            try
            {
                code = await _runInstaller(file, installLimit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _log($"Installer del Windows App Runtime ancora in esecuzione dopo {_installTimeout}: interrotto.");
                return RepairOutcome.InstallFailed;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                // 740 = ERROR_ELEVATION_REQUIRED: l'installer vorrebbe l'amministratore.
                _log($"Installer del Windows App Runtime non avviato: {ex}");
                return RepairOutcome.InstallFailed;
            }
            _log($"Installer del Windows App Runtime terminato con codice 0x{code:X8}.");
            return code == 0 ? RepairOutcome.Installed : RepairOutcome.InstallFailed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"Cartella temporanea del Windows App Runtime non utilizzabile ({dir}): {ex}");
            return RepairOutcome.DownloadFailed;
        }
        finally
        {
            DeleteDirectory(dir, _log);
            TryDeleteIfEmpty(_tempRoot);
        }
    }

    private async Task DownloadAsync(string file, Action<int>? percent, CancellationToken cancel)
    {
        using var http = new HttpClient(_handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var response = await http.GetAsync(_info.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            if (total > MaxDownloadBytes)
                throw new InvalidDataException($"Misura dichiarata {total} oltre il limite.");
            await using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long done = 0;
            int lastPercent = -1;
            while (true)
            {
                stall.CancelAfter(StallTimeout);
                var read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                if (read == 0) break;
                done += read;
                if (done > MaxDownloadBytes)
                    throw new InvalidDataException($"Download oltre {MaxDownloadBytes} byte.");
                await output.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                if (total > 0 && percent is not null)
                {
                    var p = (int)(done * 100 / total.Value);
                    if (p != lastPercent) { lastPercent = p; percent(p); }
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancel.IsCancellationRequested)
        {
            // Non l'ha chiesto l'utente: nessun dato per StallTimeout.
            throw new TimeoutException($"Nessun dato per {StallTimeout.TotalSeconds:0} secondi.", ex);
        }
    }

    /// <summary>
    /// Vero se l'errore dice che la rete manca o non arriva al server: nome non risolto, connessione
    /// rifiutata o interrotta, rete irraggiungibile, tempo scaduto (gli stessi casi dei codici WinHTTP
    /// 12002, 12007, 12029, 12030 del Setup). TLS, certificati, HTTP 4xx/5xx e il resto no.
    /// </summary>
    public static bool IsNoNetwork(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case TimeoutException:
                    return true;
                case HttpIOException io when io.HttpRequestError is HttpRequestError.ResponseEnded:
                    return true;
                case HttpRequestException h when h.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError:
                    return true;
                case HttpRequestException h when h.HttpRequestError is HttpRequestError.SecureConnectionError or HttpRequestError.InvalidResponse
                                                  || h.StatusCode is not null:
                    return false;
                case SocketException s when s.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain
                        or SocketError.NoData or SocketError.NetworkUnreachable or SocketError.NetworkDown
                        or SocketError.HostUnreachable or SocketError.HostDown or SocketError.ConnectionRefused
                        or SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.TimedOut
                        or SocketError.NetworkReset:
                    return true;
            }
        }
        return false;
    }

    public static RepairOutcome ClassifyDownloadError(Exception ex) =>
        IsNoNetwork(ex) ? RepairOutcome.NoNetwork : RepairOutcome.DownloadFailed;

    /// <summary>
    /// Apre il file in sola lettura lasciando agli altri solo la lettura (niente scrittura, rinomina o
    /// cancellazione finche' resta aperto), poi calcola lo sha256 sul file aperto. Restituisce il file
    /// aperto se lo sha256 e' quello atteso, altrimenti lo chiude e restituisce null.
    /// </summary>
    public static FileStream? OpenVerified(string path, string expectedSha256, out string actualSha256)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            actualSha256 = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                stream.Position = 0;
                return stream;
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        stream.Dispose();
        return null;
    }

    /// <summary>Toglie le cartelle lasciate da tentativi interrotti (si chiama con il mutex della riparazione in mano).</summary>
    public static void CleanStale(string tempRoot, Action<string> log)
    {
        if (!Directory.Exists(tempRoot)) return;
        foreach (var dir in Directory.EnumerateDirectories(tempRoot))
            DeleteDirectory(dir, log);
    }

    private static void DeleteDirectory(string dir, Action<string> log)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Cartella temporanea non cancellata ({dir}): {ex.Message}");
        }
    }

    private static void TryDeleteIfEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// L'installer con --quiet, per l'utente corrente, senza elevazione (CreateProcess, niente verbo
    /// runas) e senza --force (chiuderebbe le altre app che usano il runtime), come il Setup. Il suo
    /// output va nel log.
    /// </summary>
    private async Task<int> RunInstallerAsync(string file, CancellationToken cancel)
    {
        var start = new ProcessStartInfo(file, "--quiet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(file)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        _log($"Eseguo \"{file}\" --quiet");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Process.Start ha restituito null.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Tempo scaduto: l'installer (e gli eventuali figli) non devono restare vivi.
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            throw;
        }
        // Un figlio che ha ereditato le pipe le terrebbe aperte: dopo l'uscita si aspetta poco l'output.
        var drained = Task.WhenAll(output, error);
        await Task.WhenAny(drained, Task.Delay(TimeSpan.FromSeconds(5), cancel)).ConfigureAwait(false);
        foreach (var text in new[] { output.IsCompletedSuccessfully ? output.Result : "", error.IsCompletedSuccessfully ? error.Result : "" })
        {
            var trimmed = text.Trim();
            if (trimmed.Length > 0)
                _log("Installer: " + (trimmed.Length > 4000 ? trimmed[^4000..] : trimmed).Replace(Environment.NewLine, " | "));
        }
        return process.ExitCode;
    }
}

/// <summary>
/// Una sola istanza alla volta ripara il runtime (mutex con nome, per sessione). Chi lo prende
/// subito mostra il dialogo; chi deve aspettare (Waited) lo fa senza finestre e poi ritenta solo il
/// bootstrap. Un mutex abbandonato (istanza morta a meta') conta come atteso.
/// </summary>
public sealed class RepairGate : IDisposable
{
    public const string DefaultName = @"Local\" + AppIdentity.Id + ".RiparazioneRuntime";

    private readonly Mutex _mutex;

    private RepairGate(Mutex mutex, bool waited)
    {
        _mutex = mutex;
        Waited = waited;
    }

    /// <summary>Vero se un'altra istanza lo teneva (o l'ha abbandonato): la riparazione l'ha gia' tentata lei.</summary>
    public bool Waited { get; }

    /// <summary>Prende il mutex, aspettando se serve. Va rilasciato dallo stesso thread (Dispose).</summary>
    public static RepairGate Acquire(string name = DefaultName)
    {
        var mutex = new Mutex(false, name);
        try
        {
            if (mutex.WaitOne(0)) return new RepairGate(mutex, waited: false);
            try { mutex.WaitOne(); }
            catch (AbandonedMutexException) { }
            return new RepairGate(mutex, waited: true);
        }
        catch (AbandonedMutexException)
        {
            return new RepairGate(mutex, waited: true);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try { _mutex.ReleaseMutex(); }
        catch (ApplicationException) { }
        _mutex.Dispose();
    }
}
