using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using BackDropped.Core;
using static BackDropped.Core.Lang;

namespace BackDropped;

/// <summary>
/// Punto d'ingresso scritto a mano (modello: WindowsAppSDK-Samples, AppLifecycle/Instancing).
/// L'istanza singola si decide qui, prima di <see cref="Application.Start"/>: un secondo lancio
/// passa la sua richiesta all'istanza gia' aperta ed esce senza mai creare una finestra.
/// </summary>
public static class Program
{
    private const string InstanceKey = AppIdentity.Id;

    /// <summary>
    /// Dove stanno impostazioni, log, Python e motore (Fase 5): installata, relativi all'exe e in
    /// %LOCALAPPDATA%\BackDropped; in sviluppo accanto all'exe, come prima.
    /// </summary>
    internal static AppLayout Layout { get; } = AppLayout.Detect(AppContext.BaseDirectory);

    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        // Registrazione del menu del tasto destro: un comando secco, niente finestra ne' istanza singola.
        if (ShellIntegration.IsCommand(args))
            return ShellIntegration.Run(args[0]);

        // Disinstallazione (Fase 5), solo se l'utente l'ha scelto: via i dati dell'app.
        if (DataCleanup.IsCommand(args))
            return UninstallData(DataCleanup.WithModels(args));

        // Da qui in poi servono WinUI e AppLifecycle: il Windows App Runtime va agganciato prima
        // (app framework-dependent, Fase 5b). Se manca l'utente ha gia' visto il messaggio.
        if (!WindowsRuntimeBootstrap.TryInitialize())
            return 1;

        // La prima attivazione non passa da Activated: i suoi argomenti sono quelli del processo
        // (args = Environment.GetCommandLineArgs()[1..], senza l'exe). Si mette in coda prima di
        // registrarsi, cosi' precede qualunque lancio reindirizzato e l'ordine dei lotti resta
        // quello dei clic. Se poi questa non e' l'istanza principale, il buffer muore col processo.
        App.Post(PendingActivation.FromArgs(args));

        // Il gestore va agganciato PRIMA di registrare la chiave: appena registrati, un secondo
        // lancio puo' gia' reindirizzare, e un'attivazione che arriva senza gestori viene
        // scartata in silenzio (RedirectActivationToAsync risulta comunque riuscita). Verificato
        // con lanci a raffica: agganciandolo dopo, una richiesta su quattro e' andata persa.
        // Quando questa e' l'istanza principale, FindOrRegisterForKey restituisce proprio
        // GetCurrent(); nell'istanza che reindirizza il gestore resta inerte.
        AppInstance.GetCurrent().Activated += OnActivated;

        var main = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (!main.IsCurrent)
            return RedirectTo(main) ? 0 : 1;

        // Installata dopo una copia di sviluppo o un aggiornamento da una versione che teneva il file
        // accanto all'exe: le impostazioni si copiano una volta in %LOCALAPPDATA%\BackDropped.
        try
        {
            if (Layout.MigrateLegacySettings())
                Log($"Impostazioni copiate da {Layout.LegacySettingsPath} in {Layout.SettingsPath}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Impostazioni non copiate da {Layout.LegacySettingsPath}: {ex.Message}");
        }

        // L'elenco temporaneo scritto dal menu del tasto destro e' gia' stato letto (App.Post qui
        // sopra): lo cancella solo l'istanza principale, quella che reindirizza lo lascia a lei.
        ShellHandoff.DeleteListsIn(args, ShellHandoff.DefaultDirectory);

        // Dopo un aggiornamento il menu registrato da questo exe punta ancora alla copia vecchia
        // delle DLL: si rifa' prima che la pagina Impostazioni ne legga lo stato. Pochi ms, e solo
        // quando serve (review M16).
        ShellIntegration.RefreshIfStale();

        // R7: senza Job Object il motore potrebbe sopravvivere a un'uccisione dell'app, ma
        // l'app funziona lo stesso; meglio un avviso nel log che rinunciare ad aprirsi.
        try { JobObject.AssignCurrentProcess(); }
        catch (Exception ex) { Log($"Job Object non assegnato, il motore potrebbe restare orfano: {ex.Message}"); }

        // La lingua dei testi di WinUI (descrizioni del pulsante Indietro, menu delle caselle di testo) e
        // delle risorse dell'app: la stessa dei nostri testi (Lang), anche quando la sceglie BACKDROPPED_LANG.
        try { Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = Lang.Tag; }
        catch (Exception ex) { Log($"Lingua di WinUI non impostata ({Lang.Tag}): {ex.Message}"); }

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
        return 0;
    }

    // Arriva su un thread del pool, non su quello della UI: qui si analizza e basta, l'accodamento
    // nel controller lo fa App.Post portandolo sul thread della finestra.
    private static void OnActivated(object? sender, AppActivationArguments e)
    {
        try
        {
            if (e.Kind == ExtendedActivationKind.Launch
                && e.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch)
            {
                // Per un'app unpackaged Arguments e' la riga di comando intera del secondo
                // processo, exe compreso, cosi' come e' stata scritta (verificato: con
                // Start-Process e' il percorso completo fra virgolette, da cmd puo' mancare
                // ".exe"). StripExecutable toglie quel primo token.
                var tokens = CommandLine.StripExecutable(CommandLine.Split(launch.Arguments ?? ""));
                App.Post(PendingActivation.FromArgs(tokens));
                ShellHandoff.DeleteListsIn(tokens, ShellHandoff.DefaultDirectory);
            }
            else
            {
                Log($"Attivazione ignorata: tipo {e.Kind}.");
            }
        }
        catch (Exception ex)
        {
            // Un'eccezione qui finirebbe nel thread del pool e chiuderebbe l'app con tutta la coda.
            Log($"Richiesta ricevuta non leggibile: {ex}");
            App.Post(new PendingActivation(null, T("Impossibile leggere la richiesta ricevuta. Dettagli nel log.", "Can't read the received request. See the log for details.")));
        }
    }

    // Il reindirizzamento e' asincrono, ma Main deve restare vivo finche' non e' consegnato,
    // altrimenti la richiesta si perde. CoWaitForMultipleObjects tiene il thread STA in ascolto
    // dei messaggi COM durante l'attesa (come fa il campione Microsoft).
    private static bool RedirectTo(AppInstance main)
    {
        var args = AppInstance.GetCurrent().GetActivatedEventArgs();
        Exception? failure = null;
        using var done = new ManualResetEvent(false);
        Task.Run(() =>
        {
            try { main.RedirectActivationToAsync(args).AsTask().Wait(); }
            catch (Exception ex) { failure = ex; }
            finally { done.Set(); }
        });

        _ = CoWaitForMultipleObjects(CWMO_DEFAULT, INFINITE, 1,
            [done.SafeWaitHandle.DangerousGetHandle()], out _);

        if (failure is not null)
        {
            Log($"Reindirizzamento all'istanza aperta fallito: {failure.GetBaseException().Message}");
            return false;
        }

        // Questo processo e' stato lanciato dall'utente e puo' cedere il primo piano: la finestra
        // gia' aperta viene davanti, cosi' si vede dove sono finite le foto. Se non c'e' ancora
        // (istanza in avvio) pazienza: la sua prima Activate la mostrera'.
        try
        {
            var handle = Process.GetProcessById((int)main.ProcessId).MainWindowHandle;
            if (handle != IntPtr.Zero) SetForegroundWindow(handle);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
        return true;
    }

    /// <summary>
    /// --disinstalla-dati [--con-modelli]: toglie %LOCALAPPDATA%\BackDropped e, se chiesto, i
    /// modelli scaricati dall'app (registro <see cref="DownloadedModels"/>) dalla cache di HuggingFace. Niente app.log (la cartella dei log e' fra le
    /// cose da togliere): l'esito va su stderr. 0 = tutto tolto, 1 = qualcosa e' rimasto.
    /// </summary>
    private static int UninstallData(bool withModels)
    {
        try
        {
            IReadOnlyList<(string Repo, string Revision)> repos = [];
            string? hub = null;
            if (withModels)
            {
                // Solo le revisioni del registro, cioe' scaricate davvero dall'app (il registro sta nei dati,
                // che Run toglie: si legge prima). Mai quelle dei cataloghi: una revisione che era gia' nella
                // cache condivisa di un altro programma non e' nel registro e deve restare. Niente registro
                // (versioni precedenti, mai pubblicate) = nessun modello tolto: meglio lasciare file che
                // cancellare quelli di altri.
                repos = DownloadedModels.Load(DownloadedModels.PathIn(Layout.DataDirectory));
                hub = DataCleanup.HubCache(Environment.GetEnvironmentVariable,
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            }
            // La cartella si ricontrolla dentro Run: deve essere %LOCALAPPDATA%\BackDropped, altrimenti niente.
            var result = DataCleanup.Run(Layout.DataDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), hub, repos);
            foreach (var path in result.Remaining)
                Console.Error.WriteLine($"Non cancellato (in uso?): {path}");
            return result.Complete ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{DataCleanup.Option} non riuscito: {ex.Message}");
            return 1;
        }
    }

    // Oltre questa misura app.log diventa app.old.log: due file al massimo, mai una crescita senza fine.
    private const long MaxLogBytes = 1024 * 1024;
    private static readonly object LogGate = new();

    /// <summary>
    /// Una WinExe non ha console: queste righe finiscono anche in logs\app.log (accanto all'exe in
    /// sviluppo, in %LOCALAPPDATA%\BackDropped installata), vicino ai log dei lotti. Best effort: un log che non si scrive non deve mai fermare l'app.
    /// </summary>
    internal static void Log(string message)
    {
        Debug.WriteLine(message);
        Console.Error.WriteLine(message);
        try
        {
            var dir = Layout.LogDirectory;
            var path = Path.Combine(dir, "app.log");
            // Il PID distingue l'istanza principale da quelle che reindirizzano ed escono.
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {message}{Environment.NewLine}";
            lock (LogGate)
            {
                Directory.CreateDirectory(dir);
                if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes)
                    File.Move(path, Path.Combine(dir, "app.old.log"), overwrite: true);
                File.AppendAllText(path, line, new System.Text.UTF8Encoding(false));
            }
        }
        catch (Exception)
        {
            // Disco pieno, cartella non scrivibile, file tenuto da un'altra istanza: si rinuncia.
        }
    }

    private const uint CWMO_DEFAULT = 0;
    private const uint INFINITE = 0xFFFFFFFF;

    [DllImport("ole32.dll")]
    private static extern uint CoWaitForMultipleObjects(uint dwFlags, uint dwMilliseconds, uint nHandles,
        IntPtr[] pHandles, out uint dwIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
