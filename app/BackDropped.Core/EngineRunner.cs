using System.Diagnostics;
using System.Text;
using static BackDropped.Core.Lang;

namespace BackDropped.Core;

public sealed record EngineExit(int ExitCode, bool SawDone, string LogPath);

public interface IEngineRunner
{
    /// <summary>Annulla un file solo (indice nel lotto, base 0).</summary>
    void Skip(int index);

    /// <summary>Annulla tutto il lotto.</summary>
    void CancelAll();

    /// <summary>Termina a processo uscito, dopo l'ultima riga di stdout e con il log chiuso.</summary>
    Task<EngineExit> Completion { get; }
}

/// <summary>Un processo del motore per lotto: lo lancia, ne legge gli eventi, gli manda i comandi.</summary>
public sealed class EngineRunner : IEngineRunner
{
    /// <summary>Log di lotto conservati nella cartella dei log (spec §4.4: gli ultimi N lotti).</summary>
    public const int KeptLogs = 50;

    private readonly Process _process;
    private readonly object _stdinLock = new();
    private readonly string? _listPath;
    private readonly string _logPath;
    private readonly TaskCompletionSource<EngineExit> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _sawDone;

    public Task<EngineExit> Completion => _completion.Task;

    private EngineRunner(Process process, string? listPath, string logPath)
    {
        _process = process;
        _listPath = listPath;
        _logPath = logPath;
    }

    public static EngineRunner Start(EngineSettings settings, string preset, IReadOnlyList<string> files, Action<EngineEvent> onEvent)
    {
        CheckPaths(settings);

        // L'elenco passa da file e non dalla riga di comando: con molti file o percorsi
        // lunghi la riga supererebbe il limite di Windows.
        var listPath = Path.Combine(Path.GetTempPath(), $"removebg-elenco-{Guid.NewGuid():N}.txt");
        File.WriteAllLines(listPath, files, new UTF8Encoding(false));

        var args = BatchArgs(settings, preset, listPath);
        try
        {
            return Launch(settings, args, listPath, "lotto", onEvent);
        }
        catch
        {
            try { File.Delete(listPath); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Gli argomenti del motore per un lotto, dopo EngineArgs (puri, provati dai test).</summary>
    public static IReadOnlyList<string> BatchArgs(EngineSettings settings, string preset, string listPath)
    {
        var args = new List<string> { "--preset", preset };
        // Solo se serve: senza argomenti il motore usa i suoi predefiniti, come prima della 2d.
        if (settings.ModelFor(preset) is { Length: > 0 } model && model != ModelCatalog.DefaultModels.GetValueOrDefault(preset))
            args.AddRange(["--model", model]);
        if (settings.Device == "cpu")
            args.AddRange(["--device", "cpu"]);
        // «Usa la scheda anche se ha poca memoria» (Fase 5): il motore salta la soglia di 6 GB.
        // «Solo processore» vince sempre.
        else if (settings.ForceGpu)
            args.AddRange(["--device", "cuda", "--forza-gpu"]);
        // Solo il catalogo scaricato (Fase 2e): quello incluso il motore lo legge da se'. Con il solo
        // catalogo incluso un motore precedente alla 2e funziona ancora; con uno scaricato serve un
        // motore che conosce --catalogo (nel pacchetto viaggiano insieme).
        if (settings.CatalogPath is { } catalog)
            args.AddRange(["--catalogo", catalog]);
        args.AddRange(["--files-from", listPath]);
        return args;
    }

    /// <summary>
    /// Un comando di gestione dei modelli (Fase 2e): «modelli», «scarica &lt;chiave&gt;», «rimuovi
    /// &lt;chiave&gt;», con gli stessi argomenti del motore davanti e lo stesso contratto su stdout.
    /// Il log va in modelli-*.log accanto a quelli dei lotti; CancelAll manda «cancel».
    /// </summary>
    public static EngineRunner StartCommand(EngineSettings settings, IReadOnlyList<string> commandArgs, Action<EngineEvent> onEvent)
    {
        CheckPaths(settings);
        return Launch(settings, commandArgs, null, "modelli", onEvent);
    }

    // Messaggi gia' per l'utente, uguali per le foto e per i comandi dei modelli: la barra che li mostra dice di cosa si tratta.
    private static void CheckPaths(EngineSettings settings)
    {
        if (!File.Exists(settings.PythonPath))
            throw new FileNotFoundException(T($"Python non trovato in {settings.PythonPath}. Controlla il percorso in Impostazioni > Avanzate.", $"Python not found at {settings.PythonPath}. Check the path in Settings > Advanced."), settings.PythonPath);
        if (!Directory.Exists(settings.WorkingDirectory))
            throw new DirectoryNotFoundException(T($"La cartella dell'app {settings.WorkingDirectory} non esiste. Reinstalla l'app.", $"The app folder {settings.WorkingDirectory} doesn't exist. Reinstall the app."));
    }

    private static EngineRunner Launch(EngineSettings settings, IReadOnlyList<string> args, string? listPath, string logPrefix,
        Action<EngineEvent> onEvent)
    {
        Directory.CreateDirectory(settings.LogDirectory);
        var (logStream, logPath) = CreateLog(settings.LogDirectory, logPrefix);
        PruneLogs(settings.LogDirectory, logPrefix);

        var psi = new ProcessStartInfo(settings.PythonPath)
        {
            // Mai la cartella da cui e' stata lanciata l'app (spec §4.4): e' quella dell'utente,
            // per esempio Download, e con "python -m" finirebbe in sys.path.
            WorkingDirectory = settings.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Senza BOM: il motore riconosce i comandi con startswith("skip ") su righe
            // intere, e un BOM davanti al primo comando lo renderebbe irriconoscibile.
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in settings.EngineArgs)
            psi.ArgumentList.Add(a);
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        ApplyEnvironment(psi, settings);

        var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch
        {
            logStream.Dispose();
            throw;
        }

        var runner = new EngineRunner(process, listPath, logPath);
        runner.Pump(onEvent, logStream);
        return runner;
    }

    /// <summary>L'ambiente dei processi Python del motore (foto e comandi dei modelli passano tutti da Launch).</summary>
    public static void ApplyEnvironment(ProcessStartInfo psi, EngineSettings settings)
    {
        // stderr di Python altrimenti usa la code page locale e il log perde gli accenti.
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        // I testi del motore nella lingua dell'app, sempre: anche se Windows o l'ambiente dicono altro.
        Lang.ApplyTo(psi.Environment);
        // Installata: la cache di numba (pymatting) sta nei dati dell'utente, non nella cartella del programma.
        if (settings.NumbaCacheDirectory is { Length: > 0 } numba) psi.Environment["NUMBA_CACHE_DIR"] = numba;
        // Il codice incluso di withoutbg (removebg\terzi\withoutbg\models.py) legge WITHOUTBG_MODEL_PATH e
        // caricherebbe un modello qualunque al posto di quello del catalogo: le WITHOUTBG_* non passano.
        foreach (var name in psi.Environment.Keys.Where(k => k.StartsWith("WITHOUTBG_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(name);
    }

    internal static (FileStream, string) CreateLog(string dir, string prefix)
    {
        // Il suffisso casuale rende il nome unico anche per due lotti nello stesso secondo.
        for (var attempt = 0; ; attempt++)
        {
            var path = Path.Combine(dir, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.log");
            try
            {
                return (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), path);
            }
            catch (IOException) when (attempt < 5 && File.Exists(path)) { }
        }
    }

    // I nomi portano data e ora (CreateLog), quindi l'ordine dei nomi e' quello del tempo.
    // Best effort: un log che non si cancella (aperto, permessi) resta e si riprova al prossimo lotto.
    internal static void PruneLogs(string dir, string prefix)
    {
        try
        {
            var old = Directory.GetFiles(dir, $"{prefix}-*.log")
                .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                .Skip(KeptLogs);
            foreach (var path in old)
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Pump(Action<EngineEvent> onEvent, FileStream logStream)
    {
        var log = new StreamWriter(logStream, new UTF8Encoding(false)) { AutoFlush = true };
        // stderr (anche dei log delle librerie) e il messaggio di un gestore che lancia
        // finiscono nello stesso file da due thread: la lock evita righe mescolate.
        // Best effort: un errore di scrittura (disco pieno) non deve fermare la lettura di stderr,
        // altrimenti il motore riempie la pipe, si blocca e la coda resta ferma per sempre.
        void WriteLog(string text)
        {
            try { lock (log) log.WriteLine(text); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }

        var stdout = Task.Run(async () =>
        {
            // ReadLineAsync restituisce null a fine flusso: quel null non va mai a Parse.
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                var ev = EngineEvent.Parse(line);
                if (ev is DoneEvent)
                    _sawDone = true;
                try
                {
                    onEvent(ev);
                }
                catch (Exception ex)
                {
                    // Un callback che lancia non deve fermare la lettura: il motore
                    // riempirebbe la pipe e si bloccherebbe.
                    WriteLog($"[app] eccezione nel gestore di eventi: {ex}");
                }
            }
        });

        var stderr = Task.Run(async () =>
        {
            while (await _process.StandardError.ReadLineAsync() is { } line)
                WriteLog(line);
        });

        // Il completamento aspetta l'uscita del processo E la fine di entrambi i flussi:
        // altrimenti l'ultimo evento (di solito "done") potrebbe arrivare dopo Completion.
        _ = Task.Run(async () =>
        {
            try
            {
                await _process.WaitForExitAsync();
                await Task.WhenAll(stdout, stderr);
                // Anche la chiusura del log e' best effort: un lotto riuscito non diventa un errore
                // perche' il disco e' pieno.
                try { log.Dispose(); } catch (IOException) { }
                var exitCode = _process.ExitCode;
                _process.Dispose();
                if (_listPath is not null)
                {
                    try { File.Delete(_listPath); } catch (IOException) { }
                }
                _completion.SetResult(new EngineExit(exitCode, _sawDone, _logPath));
            }
            catch (Exception ex)
            {
                _completion.SetException(ex);
            }
        });
    }

    public void Skip(int index) => Send($"skip {index}");

    public void CancelAll() => Send("cancel");

    private void Send(string command)
    {
        lock (_stdinLock)
        {
            try
            {
                // Ogni comando termina con \n e viene svuotato subito: il motore legge
                // solo righe complete.
                _process.StandardInput.Write(command + "\n");
                _process.StandardInput.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Processo gia' uscito: il comando non serve piu'.
            }
        }
    }
}
