using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using static BackDropped.Core.Lang;

namespace BackDropped.Core;

// ---------------------------------------------------------------- rilevamento della scheda

/// <summary>Una scheda video come la vede DXGI: nome, produttore (0x10DE = NVIDIA) e memoria dedicata.</summary>
public sealed record GpuAdapterInfo(string Name, uint VendorId, long DedicatedBytes);

/// <summary>La NVIDIA scelta (quella con piu' memoria).</summary>
public sealed record NvidiaCard(string Name, long MemoryBytes);

public enum NvidiaAdvice
{
    /// <summary>Nessuna NVIDIA: il supporto non serve.</summary>
    None,
    /// <summary>NVIDIA sotto i 6 GB: il motore la usa solo con «Usa la scheda anche se ha poca memoria».</summary>
    ForcedOnly,
    /// <summary>NVIDIA da 6 GB in su: il supporto e' consigliato.</summary>
    Recommended,
}

/// <summary>
/// C'e' una NVIDIA, e con quanta memoria? Si chiede a DXGI (nessun processo figlio, niente
/// nvidia-smi). La soglia e' quella di <c>pick_device</c> del motore: 6 GB (in GiB, come torch).
/// </summary>
public static class NvidiaDetection
{
    public const uint NvidiaVendorId = 0x10DE;
    public const long ThresholdBytes = 6L * 1024 * 1024 * 1024;

    public static NvidiaCard? Pick(IEnumerable<GpuAdapterInfo> adapters) => adapters
        .Where(a => a.VendorId == NvidiaVendorId)
        .OrderByDescending(a => a.DedicatedBytes)
        .Select(a => new NvidiaCard(a.Name, a.DedicatedBytes))
        .FirstOrDefault();

    public static NvidiaAdvice AdviceFor(NvidiaCard? card) =>
        card is null ? NvidiaAdvice.None
        : card.MemoryBytes >= ThresholdBytes ? NvidiaAdvice.Recommended
        : NvidiaAdvice.ForcedOnly;

    public static NvidiaCard? Detect() => Pick(Adapters());

    /// <summary>Le schede hardware secondo DXGI. Non lancia mai: un errore vale «nessuna scheda».</summary>
    public static IReadOnlyList<GpuAdapterInfo> Adapters()
    {
        var list = new List<GpuAdapterInfo>();
        IDXGIFactory1? factory = null;
        try
        {
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out var unknown) < 0 || unknown == IntPtr.Zero) return list;
            try { factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(unknown); }
            finally { Marshal.Release(unknown); }
            for (uint i = 0; i < 64; i++)
            {
                if (factory.EnumAdapters1(i, out var adapter) < 0 || adapter is null) break;
                try
                {
                    if (adapter.GetDesc1(out var desc) >= 0 && (desc.Flags & DxgiAdapterFlagSoftware) == 0)
                        list.Add(new GpuAdapterInfo(desc.Description.TrimEnd('\0').Trim(), desc.VendorId, (long)desc.DedicatedVideoMemory));
                }
                finally { Marshal.ReleaseComObject(adapter); }
            }
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException
            or InvalidCastException or MarshalDirectiveException)
        {
        }
        finally
        {
            if (factory is not null) Marshal.ReleaseComObject(factory);
        }
        return list;
    }

    private const uint DxgiAdapterFlagSoftware = 2;

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint LuidLowPart;
        public int LuidHighPart;
        public uint Flags;
    }

    // Solo l'ordine delle voci della vtable conta: i metodi mai chiamati hanno firme di comodo.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumAdapters();
        void MakeWindowAssociation();
        void GetWindowAssociation();
        void CreateSwapChain();
        void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1? adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void SetPrivateData();
        void SetPrivateDataInterface();
        void GetPrivateData();
        void GetParent();
        void EnumOutputs();
        void GetDesc();
        void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }
}

// ---------------------------------------------------------------- testi

/// <summary>I testi del supporto NVIDIA (glossario: «scheda video NVIDIA», mai CUDA o GPU).</summary>
public static class NvidiaTexts
{
    public static string Header => T("Supporto scheda video NVIDIA", "NVIDIA graphics card support");

    /// <summary>La dimensione del download, scritta in un posto solo: tutti i testi dell'app la leggono da qui.</summary>
    public static string DownloadSize => T("2,5 GB", "2.5 GB");

    // Il titolo della barra dice gia' di quale supporto si tratta («... non installato»): qui solo il motivo.
    public static string NetworkError => T("Download non riuscito. Controlla la connessione a Internet e riprova.", "Download failed. Check your internet connection and try again.");

    public static string InstallFailed => T("Installazione non riuscita. Dettagli nel log.", "Installation failed. See the log for details.");

    public static string RemoveFailed => T("Rimozione non riuscita. Dettagli nel log.", "Removal failed. See the log for details.");

    public static string MissingFiles => T("File dell'app mancanti. Reinstalla l'app.", "App files are missing. Reinstall the app.");

    public static string Card(NvidiaCard card) => $"{card.Name} · {Gigabytes(card.MemoryBytes)}";

    /// <summary>«2 GB», «11,9 GB» («11.9 GB» in inglese): una cifra decimale solo se serve.</summary>
    public static string Gigabytes(long bytes)
    {
        var gb = Math.Round(bytes / (1024.0 * 1024 * 1024), 1);
        return gb.ToString(gb % 1 == 0 ? "0" : "0.0", Culture) + " GB";
    }

    public static string NoSpace(string drive) =>
        T($"Spazio insufficiente: servono almeno {Gigabytes(NvidiaRuntime.RequiredFreeBytes)} liberi su {drive}.",
          $"Not enough space: {Gigabytes(NvidiaRuntime.RequiredFreeBytes)} free needed on {drive}.");
}

// ---------------------------------------------------------------- runtime\gpu

/// <summary>
/// Il supporto NVIDIA su disco (contratto della Fase 5): <c>runtime\gpu</c> con <c>torch\</c> e il
/// file <c>.completo</c> scritto alla fine di un'installazione riuscita. Si installa in
/// <c>gpu.tmp</c> con il pip del runtime (hash obbligatori, nessuna dipendenza in piu') e si rinomina.
/// </summary>
public sealed class NvidiaRuntime(string runtimeDirectory, string? pipTempRoot = null)
{
    /// <summary>Il download e' circa 2,5 GB e pip scompatta accanto: sotto questa soglia non si parte.</summary>
    public const long RequiredFreeBytes = 6L * 1024 * 1024 * 1024;

    public const string MarkerFileName = ".completo";

    public string RuntimeDirectory { get; } = runtimeDirectory;
    public string GpuDirectory => Path.Combine(RuntimeDirectory, "gpu");
    public string TempDirectory => Path.Combine(RuntimeDirectory, "gpu.tmp");
    public string LockFile => Path.Combine(RuntimeDirectory, "gpu-requirements.lock");
    public string PythonPath => Path.Combine(RuntimeDirectory, "python", "python.exe");
    private string MarkerPath => Path.Combine(GpuDirectory, MarkerFileName);

    /// <summary>
    /// Dove pip mette le sue cartelle temporanee (una per installazione, TMP/TEMP del suo processo): sotto la
    /// cartella dei dati dell'app, non in %TEMP%, cosi' un download annullato non lascia fino a 2,5 GB in giro.
    /// Senza una cartella dati (test, sviluppo) e' <c>runtime\gpu.pip-tmp</c>.
    /// </summary>
    public string PipTempRoot { get; } = pipTempRoot ?? Path.Combine(runtimeDirectory, "gpu.pip-tmp");

    public bool IsInstalled => Directory.Exists(Path.Combine(GpuDirectory, "torch")) && File.Exists(MarkerPath);

    /// <summary>
    /// Installato, ma con un <c>gpu-requirements.lock</c> diverso da quello di questa versione dell'app
    /// (un aggiornamento dell'app lascia <c>runtime\gpu</c> e puo' portare un'altra torch): il vecchio
    /// supporto continua a funzionare, ma va aggiornato. Vale anche con .completo vuoto, illeggibile o
    /// senza hash (scritto da una versione precedente) e con il lock mancante.
    /// </summary>
    public bool NeedsUpdate
    {
        get
        {
            if (!IsInstalled) return false;
            var current = LockHash();
            if (current is null) return true;
            try { return !string.Equals(File.ReadAllText(MarkerPath).Trim(), current, StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
    }

    /// <summary>Lo sha256 (esadecimale minuscolo) del lock com'e' ora; null se manca o non si legge.</summary>
    private string? LockHash()
    {
        try { return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(LockFile))).ToLowerInvariant(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // L'hash del lock letto prima di lanciare pip: scritto in .completo a installazione finita, cosi'
    // un lock sostituito durante il download non fa passare per aggiornato un gpu fatto con l'altro.
    private string? _installLockHash;

    /// <summary>
    /// python.exe -m pip install --target gpu.tmp --require-hashes --no-deps -r gpu-requirements.lock,
    /// piu': --isolated (niente pip.ini ne' variabili PIP_ dell'utente), --no-cache-dir (niente 2,5 GB
    /// in piu' nella cache di pip), --progress-bar raw (righe «Progress X of Y» leggibili dall'app).
    /// </summary>
    public IReadOnlyList<string> PipArguments() =>
    [
        "-m", "pip", "install", "--target", TempDirectory, "--require-hashes", "--no-deps", "-r", LockFile,
        "--isolated", "--no-cache-dir", "--no-input", "--disable-pip-version-check", "--progress-bar", "raw",
    ];

    /// <summary>Null se si puo' partire, altrimenti il messaggio per l'utente.</summary>
    public string? CheckBeforeInstall(long freeBytes)
    {
        if (!File.Exists(LockFile) || !File.Exists(PythonPath)) return NvidiaTexts.MissingFiles;
        if (freeBytes < RequiredFreeBytes)
            return NvidiaTexts.NoSpace(Path.GetPathRoot(Path.GetFullPath(RuntimeDirectory)) ?? RuntimeDirectory);
        return null;
    }

    /// <summary>pip ha finito di scrivere gpu.tmp (c'e' torch): resta solo <see cref="CompleteInstall"/>.</summary>
    public bool IsDownloaded => Directory.Exists(Path.Combine(TempDirectory, "torch"));

    /// <summary>
    /// Toglie un gpu.tmp rimasto da un'installazione interrotta. Si chiama dal thread della finestra e sotto
    /// la lock della coda, e gpu.tmp puo' pesare gigabyte: qui solo un rename da parte (subito), la
    /// cancellazione va in background. Se il rename non riesce si cancella qui, come prima.
    /// </summary>
    public void PrepareInstall()
    {
        _installLockHash = LockHash();
        if (!Directory.Exists(TempDirectory)) return;
        var aside = NewAsidePath();
        try { Directory.Move(TempDirectory, aside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteDirectory(TempDirectory);
            return;
        }
        _ = Task.Run(() =>
        {
            try { DeleteDirectory(aside); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* resta da parte: DeleteAside la ritrova */ }
        });
    }

    /// <summary>Prefisso delle cartelle messe da parte (mai nel ._pth, quindi mai in sys.path) in attesa di essere cancellate.</summary>
    public const string AsidePrefix = "gpu.da-togliere";

    /// <summary>Quanti tentativi e quanta attesa per un rename tenuto fermo da antivirus o indicizzatore.</summary>
    public int MoveAttempts { get; init; } = 5;
    public TimeSpan MoveDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    private string NewAsidePath() => Path.Combine(RuntimeDirectory, AsidePrefix + "-" + Guid.NewGuid().ToString("N")[..8]);

    private void MoveWithRetries(string from, string to)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { Directory.Move(from, to); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < MoveAttempts)
            {
                Thread.Sleep(MoveDelay * attempt);
            }
        }
    }

    /// <summary>
    /// gpu.tmp diventa gpu, senza mai restare senza un supporto che funziona: prima si toglie .completo
    /// al vecchio gpu (da li' in poi non e' piu' «installato»), poi lo si rinomina da parte (atomico), poi
    /// gpu.tmp prende il suo posto (con qualche nuovo tentativo). Se lo scambio fallisce il vecchio gpu torna
    /// com'era; se riesce, il vecchio si cancella (best effort, altrimenti all'avvio dopo).
    /// </summary>
    public void CompleteInstall()
    {
        if (!Directory.Exists(Path.Combine(TempDirectory, "torch")))
            throw new IOException($"l'installazione non ha prodotto {Path.Combine(TempDirectory, "torch")}");

        string? oldMarker = null;
        try { if (File.Exists(MarkerPath)) oldMarker = File.ReadAllText(MarkerPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { oldMarker = ""; }
        if (File.Exists(MarkerPath)) File.Delete(MarkerPath);

        string? aside = null;
        try
        {
            if (Directory.Exists(GpuDirectory))
            {
                // aside si assegna solo a rename riuscito: se fallisce, il vecchio gpu e' ancora al suo posto
                // e il catch qui sotto gli rimette il marcatore.
                var target = NewAsidePath();
                MoveWithRetries(GpuDirectory, target);
                aside = target;
            }
            try
            {
                MoveWithRetries(TempDirectory, GpuDirectory);
            }
            catch
            {
                if (aside is not null) { Directory.Move(aside, GpuDirectory); aside = null; }
                throw;
            }
        }
        catch
        {
            // Il vecchio gpu (se c'era e non si e' mosso o e' tornato) riprende il suo marcatore.
            if (oldMarker is not null && Directory.Exists(GpuDirectory) && aside is null)
            {
                try { File.WriteAllText(MarkerPath, oldMarker); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        // Senza un lock leggibile resta il marcatore vuoto: il prossimo avvio chiede l'aggiornamento.
        File.WriteAllText(MarkerPath, _installLockHash ?? LockHash() ?? "");
        DeleteAside();
    }

    /// <summary>
    /// Un gpu senza .completo (rimozione interrotta, installazione a meta') non deve restare dov'e':
    /// il ._pth lo mette davanti a cpu e un torch rotto farebbe fallire ogni foto. Si rinomina da parte
    /// (veloce); la cancellazione e' <see cref="DeleteAside"/>. Va chiamato prima che parta qualunque motore.
    /// </summary>
    public void QuarantineIncomplete()
    {
        if (!Directory.Exists(GpuDirectory) || File.Exists(MarkerPath)) return;
        MoveWithRetries(GpuDirectory, NewAsidePath());
    }

    /// <summary>Best effort: cancella le cartelle messe da parte; quelle che non si lasciano togliere restano per la prossima volta.</summary>
    public void DeleteAside()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(RuntimeDirectory, AsidePrefix + "*").ToList())
            {
                try { DeleteDirectory(dir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { }
    }

    /// <summary>Best effort: toglie gpu.tmp dopo un'installazione non riuscita o annullata.</summary>
    public void DiscardTemp()
    {
        try { DeleteDirectory(TempDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Crea la cartella temporanea di un'installazione di pip.</summary>
    public string CreatePipTemp()
    {
        var path = Path.Combine(PipTempRoot, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Best effort: toglie la cartella temporanea di pip (anche con file di sola lettura); non segue le giunzioni.</summary>
    public static void DeletePipTemp(string path)
    {
        try { DeleteDirectory(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Le cartelle temporanee di pip rimaste da un'installazione interrotta male (arresto forzato). Si elencano
    /// subito, all'avvio, e si cancellano dopo: una installazione nuova non rischia di perdere la sua.
    /// </summary>
    public IReadOnlyList<string> StalePipTemps()
    {
        try
        {
            return Directory.Exists(PipTempRoot) ? Directory.EnumerateDirectories(PipTempRoot).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// Prima .completo (da li' in poi non e' piu' «installato»), poi gpu si rinomina da parte (atomico: da
    /// li' il motore non lo vede piu', anche se la cancellazione viene interrotta o un file e' bloccato),
    /// poi si cancella quanto e' da parte e gpu.tmp.
    /// </summary>
    public void Remove()
    {
        string? marker = null;
        try { if (File.Exists(MarkerPath)) marker = File.ReadAllText(MarkerPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { marker = ""; }
        if (File.Exists(MarkerPath)) File.Delete(MarkerPath);
        if (Directory.Exists(GpuDirectory))
        {
            try { MoveWithRetries(GpuDirectory, NewAsidePath()); }
            catch
            {
                // gpu non si e' mosso (file bloccato): resta installato com'era, non senza marcatore.
                if (marker is not null && Directory.Exists(GpuDirectory))
                {
                    try { File.WriteAllText(MarkerPath, marker); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                throw;
            }
        }
        DeleteAside();
        DeleteDirectory(TempDirectory);
    }

    // Tutti i file sotto una cartella senza entrare nei collegamenti (giunzioni, symlink): ne' la misura ne'
    // il ripiego di DeleteDirectory devono toccare file fuori da runtime\.
    private static readonly EnumerationOptions OwnFiles = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
    };

    public long SizeBytes()
    {
        try
        {
            return Directory.Exists(GpuDirectory)
                ? new DirectoryInfo(GpuDirectory).EnumerateFiles("*", OwnFiles).Sum(f => f.Length)
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    internal static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        RemoveLinks(new DirectoryInfo(path));
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (UnauthorizedAccessException)
        {
            // Un file di sola lettura ferma Directory.Delete: si tolgono gli attributi e si riprova.
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", OwnFiles))
                f.Attributes = FileAttributes.Normal;
            Directory.Delete(path, recursive: true);
        }
    }

    // Directory.Delete ricorsivo davanti a una giunzione chiama DeleteVolumeMountPoint e fallisce (bug di .NET,
    // dotnet/runtime#124830): senza privilegi con accesso negato, che il ripiego qui sopra recupera; da
    // amministratore (il runner della CI, un utente con UAC spento) con una IOException che lasciava la
    // cartella al suo posto. I collegamenti si tolgono prima, come collegamenti: mai seguiti.
    private static void RemoveLinks(DirectoryInfo dir)
    {
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        foreach (var sub in dir.EnumerateDirectories())
        {
            if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) sub.Delete();   // RemoveDirectory: solo il collegamento
            else RemoveLinks(sub);
        }
    }
}

// ---------------------------------------------------------------- righe di pip

/// <summary>Una riga di pip (stdout o stderr), portata dalla coda dei comandi come un evento del motore.</summary>
public sealed record PipLineEvent(string Line) : EngineEvent;

/// <summary>Cio' che l'app capisce delle righe di pip: il pacchetto, l'avanzamento, un errore di rete.</summary>
public static partial class PipLine
{
    [GeneratedRegex(@"^\s*Collecting\s+([A-Za-z0-9][A-Za-z0-9._-]*)", RegexOptions.CultureInvariant)]
    private static partial Regex CollectingPattern();

    [GeneratedRegex(@"^\s*Progress (\d+) of (\d+)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ProgressPattern();

    private static readonly string[] NetworkMarkers =
    [
        "Max retries exceeded", "NewConnectionError", "ConnectionError", "ConnectTimeout", "ReadTimeout",
        "Connection broken", "Could not fetch URL", "getaddrinfo failed", "Temporary failure in name resolution",
        "No connection could be made", "SSLError", "ProxyError", "Connection reset",
    ];

    /// <summary>«Installing collected packages: …»: i download sono finiti, pip scrive i file.</summary>
    public static bool IsUnpacking(string line) => line.TrimStart().StartsWith("Installing collected packages", StringComparison.Ordinal);

    public static string? Package(string line) => CollectingPattern().Match(line) is { Success: true } m ? m.Groups[1].Value : null;

    public static (long Done, long Total)? Progress(string line) =>
        ProgressPattern().Match(line) is { Success: true } m
        && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var done)
        && long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var total)
            ? (done, total)
            : null;

    public static bool IsNetworkError(string line) =>
        NetworkMarkers.Any(m => line.Contains(m, StringComparison.OrdinalIgnoreCase));
}

// ---------------------------------------------------------------- il processo di pip

/// <summary>
/// Il download del supporto NVIDIA: pip come processo figlio (nessuna finestra; nel Job Object
/// dell'app come il motore), righe nel log nvidia-*.log e come <see cref="PipLineEvent"/>. Scrive solo
/// in gpu.tmp, che nessun motore vede: per questo gira accanto ai lotti. Lo scambio gpu.tmp → gpu
/// (<see cref="NvidiaRuntime.CompleteInstall"/>) non e' suo: vuole il motore fermo e lo fa
/// <see cref="NvidiaManager"/> dalla coda dei comandi. Annullare uccide pip (non legge stdin) e toglie gpu.tmp.
/// <see cref="EngineExit.SawDone"/> = download completo, gpu.tmp pronto da scambiare (altrimenti gpu.tmp e' gia' tolto).
/// </summary>
public sealed class PipInstallRunner : IEngineRunner
{
    private readonly Process _process;
    private readonly TaskCompletionSource<EngineExit> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _cancelled;

    private PipInstallRunner(Process process) => _process = process;

    public Task<EngineExit> Completion => _completion.Task;

    /// <summary>python e args: solo per i test (un pip finto); altrimenti il pip del runtime.</summary>
    public static PipInstallRunner Start(NvidiaRuntime runtime, string logDirectory, Action<EngineEvent> onEvent,
        string? python = null, IReadOnlyList<string>? args = null)
    {
        runtime.PrepareInstall();
        Directory.CreateDirectory(logDirectory);
        var (logStream, logPath) = EngineRunner.CreateLog(logDirectory, "nvidia");
        EngineRunner.PruneLogs(logDirectory, "nvidia");
        string pipTemp;
        try { pipTemp = runtime.CreatePipTemp(); }
        catch
        {
            logStream.Dispose();
            throw;
        }

        var psi = new ProcessStartInfo(python ?? runtime.PythonPath)
        {
            WorkingDirectory = runtime.RuntimeDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args ?? runtime.PipArguments()) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        // pip non la legge, ma ogni Python che l'app avvia riceve la lingua dell'app.
        Lang.ApplyTo(psi.Environment);
        // Il Python del runtime ha gia' il suo ._pth; nulla dall'ambiente dell'utente.
        psi.Environment.Remove("PYTHONPATH");
        psi.Environment.Remove("PYTHONHOME");
        // I temporanei di pip (pip-unpack-*, fino a 2,5 GB) in una cartella nostra, cancellata a fine corsa.
        psi.Environment["TMP"] = pipTemp;
        psi.Environment["TEMP"] = pipTemp;
        psi.Environment["TMPDIR"] = pipTemp;

        var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch
        {
            logStream.Dispose();
            NvidiaRuntime.DeletePipTemp(pipTemp);
            throw;
        }
        process.StandardInput.Close();
        var runner = new PipInstallRunner(process);
        runner.Pump(runtime, onEvent, logStream, logPath, string.Join(" ", psi.ArgumentList), pipTemp);
        return runner;
    }

    private void Pump(NvidiaRuntime runtime, Action<EngineEvent> onEvent, FileStream logStream, string logPath, string commandLine,
        string pipTemp)
    {
        var log = new StreamWriter(logStream, new UTF8Encoding(false)) { AutoFlush = true };
        void WriteLog(string text)
        {
            try { lock (log) log.WriteLine(text); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
        WriteLog($"[app] {_process.StartInfo.FileName} {commandLine}");

        async Task Read(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                WriteLog(line);
                try { onEvent(new PipLineEvent(line)); }
                catch (Exception ex) { WriteLog($"[app] eccezione nel gestore di eventi: {ex}"); }
            }
        }
        var stdout = Task.Run(() => Read(_process.StandardOutput));
        var stderr = Task.Run(() => Read(_process.StandardError));

        _ = Task.Run(async () =>
        {
            try
            {
                await _process.WaitForExitAsync();
                await Task.WhenAll(stdout, stderr);
                var exitCode = _process.ExitCode;
                _process.Dispose();
                var complete = exitCode == 0 && !_cancelled && runtime.IsDownloaded;
                if (complete) WriteLog("[app] download finito: gpu.tmp si scambia con gpu appena il motore è fermo.");
                else if (exitCode == 0 && !_cancelled) WriteLog($"[app] pip non ha prodotto {Path.Combine(runtime.TempDirectory, "torch")}.");
                if (!complete)
                {
                    runtime.DiscardTemp();
                    WriteLog(_cancelled ? "[app] installazione annullata." : $"[app] installazione non riuscita (uscita {exitCode}).");
                }
                NvidiaRuntime.DeletePipTemp(pipTemp);
                try { log.Dispose(); } catch (IOException) { }
                _completion.SetResult(new EngineExit(exitCode, complete, logPath));
            }
            catch (Exception ex)
            {
                NvidiaRuntime.DeletePipTemp(pipTemp);
                _completion.SetException(ex);
            }
        });
    }

    public void Skip(int index) { }

    public void CancelAll()
    {
        _cancelled = true;
        try { _process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }
}

/// <summary>Un lavoro breve sul disco (rimozione di runtime\gpu) passato dalla coda dei comandi come un motore.</summary>
public sealed class ActionRunner : IEngineRunner
{
    private ActionRunner(Task<EngineExit> completion) => Completion = completion;

    public Task<EngineExit> Completion { get; }

    public static ActionRunner Start(Action action) =>
        new(Task.Run(() => { action(); return new EngineExit(0, true, ""); }));

    public void Skip(int index) { }

    public void CancelAll() { }
}

// ---------------------------------------------------------------- stato e comandi

public enum NvidiaStatus
{
    /// <summary>Copia di sviluppo: nessun runtime\ accanto all'app.</summary>
    Unavailable,
    NotInstalled,
    /// <summary>Installazione chiesta, il download non e' ancora partito (parte subito, accanto alle foto).</summary>
    Queued,
    Installing,
    Cancelling,
    Installed,
    /// <summary>
    /// Installato (e usato) ma fatto con un altro gpu-requirements.lock di quello di questa versione
    /// dell'app: si puo' aggiornare (Install) o rimuovere.
    /// </summary>
    UpdateNeeded,
    Removing,
}

/// <summary>
/// Durante l'installazione: il pacchetto in corso e i byte del suo download (TotalBytes null = non
/// noto); Unpacking = download finiti, pip sta scrivendo i file.
/// </summary>
public sealed record NvidiaState(NvidiaStatus Status, string? Package = null, long DoneBytes = 0, long? TotalBytes = null,
    bool Unpacking = false);

/// <summary>
/// Installa, annulla e rimuove il supporto NVIDIA passando dal <see cref="QueueController"/>: il download
/// (pip in gpu.tmp) gira accanto alle foto, lo scambio gpu.tmp → gpu e la rimozione sono comandi in coda e
/// non girano mai con un motore vivo.
/// <see cref="Changed"/> arriva sul contesto del controller o da thread di lavoro.
/// </summary>
public sealed class NvidiaManager
{
    private readonly QueueController _controller;
    private readonly Func<Action<EngineEvent>, IEngineRunner> _startInstall;
    private readonly Func<string, long> _freeBytes;
    private readonly object _gate = new();
    private NvidiaState _state;
    // L'installazione in corso: prima il download (accanto ai lotti), poi lo scambio (in coda).
    private EngineTask? _installTask;
    private Task? _installDone;
    private Task<string?>? _removal;

    public NvidiaManager(QueueController controller, NvidiaRuntime? runtime, Func<string> logDirectory,
        Func<Action<EngineEvent>, IEngineRunner>? startInstall = null, Func<string, long>? freeBytes = null)
    {
        _controller = controller;
        Runtime = runtime;
        _startInstall = startInstall ?? (onEvent => PipInstallRunner.Start(runtime!, logDirectory(), onEvent));
        _freeBytes = freeBytes ?? FreeBytes;
        if (runtime is not null)
        {
            // Prima di qualunque motore: un gpu senza .completo non deve far ombra a cpu.
            try { runtime.QuarantineIncomplete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _ = Task.Run(runtime.DeleteAside);
            // Temporanei di pip rimasti da un arresto forzato: elencati qui, cancellati in disparte.
            var stale = runtime.StalePipTemps();
            if (stale.Count > 0) _ = Task.Run(() => { foreach (var dir in stale) NvidiaRuntime.DeletePipTemp(dir); });
        }
        _state = new NvidiaState(runtime is null ? NvidiaStatus.Unavailable : DiskStatus(runtime));
    }

    private static NvidiaStatus DiskStatus(NvidiaRuntime runtime) =>
        !runtime.IsInstalled ? NvidiaStatus.NotInstalled
        : runtime.NeedsUpdate ? NvidiaStatus.UpdateNeeded
        : NvidiaStatus.Installed;

    // Come DiskStatus ma senza lanciare: serve a rimettere in piedi lo stato dopo un errore.
    private static NvidiaStatus SafeDiskStatus(NvidiaRuntime runtime)
    {
        try { return DiskStatus(runtime); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return NvidiaStatus.NotInstalled; }
    }

    public NvidiaRuntime? Runtime { get; }

    public event EventHandler? Changed;

    public NvidiaState State { get { lock (_gate) return _state; } }

    /// <summary>L'ultimo errore di installazione o rimozione, gia' per l'utente; null dopo un successo o un annullamento.</summary>
    public string? Error { get; private set; }

    /// <summary>Su disco adesso (il motore lo trova nel sys.path).</summary>
    public bool IsInstalled => Runtime?.IsInstalled == true;

    public Task<long> SizeAsync() => Runtime is null ? Task.FromResult(0L) : Task.Run(Runtime.SizeBytes);

    private static long FreeBytes(string directory)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return long.MaxValue; }
    }

    /// <summary>
    /// Installa, o aggiorna se e' «da aggiornare». Il download (pip in gpu.tmp) parte subito e gira accanto
    /// alle foto, che intanto vanno col processore; lo scambio gpu.tmp → gpu va invece nella coda dei comandi,
    /// perche' vuole il motore fermo: parte appena finiscono le foto in corso. Termina a installazione finita,
    /// riuscita o no; un secondo clic restituisce la stessa.
    /// </summary>
    public Task Install()
    {
        var runtime = Runtime;
        if (runtime is null) return Task.CompletedTask;
        lock (_gate)
        {
            if (_installDone is { } running) return running;
            if (_state.Status is NvidiaStatus.Installed or NvidiaStatus.Removing) return Task.CompletedTask;
        }
        if (runtime.CheckBeforeInstall(_freeBytes(runtime.RuntimeDirectory)) is { } problem)
        {
            Error = problem;
            Raise();
            return Task.CompletedTask;
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            Error = null;
            _state = new NvidiaState(NvidiaStatus.Queued);
            _installDone = done.Task;
        }
        Raise();

        var network = false;
        // Fuori dalla lock di questa classe: il controller chiama start con la sua lock presa, e start prende la nostra.
        var download = _controller.RunEngineTask("supporto NVIDIA", onEvent =>
        {
            lock (_gate)
            {
                if (_state.Status == NvidiaStatus.Queued) _state = new NvidiaState(NvidiaStatus.Installing);
            }
            Raise();
            return _startInstall(onEvent);
        }, isDownload: true, alongsideBatches: true, onEvent: ev =>
        {
            if (ev is not PipLineEvent { Line: var line }) return;
            lock (_gate)
            {
                if (PipLine.IsNetworkError(line)) network = true;
                if (_state.Status != NvidiaStatus.Installing) return;
                if (PipLine.IsUnpacking(line)) _state = new NvidiaState(NvidiaStatus.Installing, Unpacking: true);
                else if (PipLine.Package(line) is { } package) _state = new NvidiaState(NvidiaStatus.Installing, package);
                else if (PipLine.Progress(line) is var (doneBytes, total))
                    _state = _state with { DoneBytes = doneBytes, TotalBytes = total > 0 ? total : null };
                else return;
            }
            Raise();
        });
        lock (_gate) _installTask ??= download;
        _ = Finish();
        return done.Task;

        async Task Finish()
        {
            // Qualunque cosa succeda qui, l'installazione deve risultare finita: altrimenti Install e
            // RemoveAsync resterebbero bloccati fino al riavvio dell'app.
            try { await FinishCore().ConfigureAwait(false); }
            catch (Exception ex)
            {
                // Il testo tecnico resta nel log dell'app; all'utente la frase di sempre.
                try { _controller.Log?.Invoke($"Supporto NVIDIA: installazione interrotta da un errore: {ex}"); } catch (Exception) { }
                lock (_gate)
                {
                    // Lo stato torna a un valore vero solo se nessuna installazione nuova e' partita nel frattempo.
                    if (_state.Status is NvidiaStatus.Queued or NvidiaStatus.Installing or NvidiaStatus.Cancelling
                        && (_installDone is null || _installDone == done.Task))
                    {
                        _state = new NvidiaState(SafeDiskStatus(runtime));
                        Error = NvidiaTexts.InstallFailed;
                    }
                }
                try { Raise(); } catch (Exception) { }
            }
            finally
            {
                // Solo se e' ancora questa installazione: una nuova, partita nel frattempo, ha i suoi campi.
                lock (_gate)
                {
                    if (_installDone == done.Task)
                    {
                        _installTask = null;
                        _installDone = null;
                    }
                }
                done.TrySetResult();
            }
        }

        async Task FinishCore()
        {
            var result = await download.Completion.ConfigureAwait(false);
            if (!result.Cancelled && result.Exit is { SawDone: true })
            {
                // Download finito, gpu.tmp pronto: lo scambio aspetta in coda che il motore sia fermo.
                lock (_gate)
                {
                    if (_state.Status == NvidiaStatus.Installing) _state = new NvidiaState(NvidiaStatus.Installing, Unpacking: true);
                }
                Raise();
                var complete = _controller.RunEngineTask("completa supporto NVIDIA",
                    _ => ActionRunner.Start(() =>
                    {
                        try { runtime.CompleteInstall(); }
                        catch { runtime.DiscardTemp(); throw; }
                    }),
                    _ => { }, isDownload: true, betweenBatches: true);
                bool cancelled;
                lock (_gate)
                {
                    _installTask = complete;
                    // Annullato mentre si passava dal download allo scambio: Cancel ha trovato il download gia' finito.
                    cancelled = _state.Status == NvidiaStatus.Cancelling;
                }
                if (cancelled) _controller.CancelEngineTask(complete);
                result = await complete.Completion.ConfigureAwait(false);
                // Annullato prima di partire o mai partito: gpu.tmp scaricato non serve piu'.
                if (result.Exit is null) runtime.DiscardTemp();
            }
            lock (_gate)
            {
                // Qui l'installazione e' finita: da ora Install puo' ripartire.
                if (_installDone == done.Task)
                {
                    _installTask = null;
                    _installDone = null;
                }
                var status = DiskStatus(runtime);
                _state = new NvidiaState(status);
                // Anche un aggiornamento non riuscito e' un errore: il vecchio gpu c'e' ancora, ma non e' quello giusto.
                if (status != NvidiaStatus.Installed && !result.Cancelled)
                    // result.Error: il comando non e' partito o si e' interrotto, il motivo tecnico e' gia' nel log.
                    Error = result.Error is null && network ? NvidiaTexts.NetworkError : NvidiaTexts.InstallFailed;
            }
            Raise();
        }
    }

    /// <summary>
    /// Durante il download: pip viene fermato e gpu.tmp tolto. In attesa dello scambio: lo scambio non parte e
    /// gpu.tmp si toglie. Lo scambio gia' in corso (pochi secondi) non si ferma.
    /// </summary>
    public void Cancel()
    {
        EngineTask? task;
        lock (_gate)
        {
            if (_installDone is null) return;
            task = _installTask;
            if (_state.Status is NvidiaStatus.Queued or NvidiaStatus.Installing) _state = _state with { Status = NvidiaStatus.Cancelling };
        }
        if (task is not null) _controller.CancelEngineTask(task);
        Raise();
    }

    /// <summary>Toglie runtime\gpu, in coda come gli altri comandi. Null se riuscito, altrimenti il messaggio per l'utente.</summary>
    public Task<string?> RemoveAsync()
    {
        var runtime = Runtime;
        if (runtime is null) return Task.FromResult<string?>(null);
        lock (_gate)
        {
            if (_removal is { IsCompleted: false } running) return running;
            if (_installDone is not null) return Task.FromResult<string?>(null);
            Error = null;
            _state = new NvidiaState(NvidiaStatus.Removing);
            _removal = Core();
        }
        Raise();
        return _removal;

        async Task<string?> Core()
        {
            await Task.Yield();
            var task = _controller.RunEngineTask("rimuovi supporto NVIDIA", _ => ActionRunner.Start(runtime.Remove), _ => { });
            var result = await task.Completion.ConfigureAwait(false);
            string? error = null;
            lock (_gate)
            {
                _state = new NvidiaState(DiskStatus(runtime));
                if (result.Error is not null) Error = error = NvidiaTexts.RemoveFailed;
            }
            Raise();
            return error;
        }
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);
}
