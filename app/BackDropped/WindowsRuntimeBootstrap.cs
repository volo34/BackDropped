using Microsoft.Windows.ApplicationModel.DynamicDependency;
using BackDropped.Core;

namespace BackDropped;

/// <summary>
/// Bootstrap del Windows App Runtime (Fase 5b): l'app e' framework-dependent, quindi prima di usare
/// WinUI e AppLifecycle il pacchetto framework del runtime va aggiunto al grafo dei pacchetti del
/// processo (Bootstrapper API, guida Microsoft «Initialize the Windows App SDK Framework package
/// dynamically»). Si chiama a mano invece dell'inizializzazione automatica: Microsoft la consiglia
/// quando serve una gestione degli errori propria. Qui serve per due motivi: i comandi del Setup
/// (--register-shell-extension, --disinstalla-dati...) non usano il runtime e devono funzionare
/// anche senza; e se il runtime manca o e' incompleto (su Windows 10 basta che manchi il DDLM, Fase
/// 5c) l'app lo ripara da sola: chiede se installarlo, scarica l'installer ufficiale di Microsoft
/// (URL e sha256 di build\windows-app-runtime.json, gli stessi del Setup), lo esegue per l'utente
/// senza amministratore e ritenta il bootstrap (RuntimeRepair nel Core, dialoghi Win32 in
/// RuntimeRepairDialogs). Mai il dialogo inglese del bootstrapper (OnNoMatch_ShowUI) ne' la pagina
/// dei download di Microsoft.
/// </summary>
internal static class WindowsRuntimeBootstrap
{
    /// <summary>Versione minima del runtime, quella del pacchetto NuGet con cui l'app e' costruita (2.7.0.0).</summary>
    internal static string MinimumVersion => Microsoft.WindowsAppSDK.Runtime.Version.DotQuadString;

#if DEBUG
    // Solo nelle build Debug: con BACKDROPPED_PROVA_RUNTIME_MANCANTE=1 il bootstrap chiede un runtime
    // 2.7 che non esiste (build 65535), cosi' la riparazione si prova sul vero percorso d'errore del
    // bootstrapper senza disinstallare niente (e dopo l'installer il bootstrap fallisce ancora).
    private const string TestVariable = "BACKDROPPED_PROVA_RUNTIME_MANCANTE";
#endif

    /// <summary>
    /// Vero se il runtime e' pronto, subito o dopo la riparazione. Falso se manca ancora: l'errore
    /// e' gia' nel log e l'utente ha gia' visto il messaggio (o ha scelto Chiudi); il chiamante deve
    /// solo uscire.
    /// </summary>
    internal static bool TryInitialize()
    {
        if (TryBootstrap(out var failure))
            return true;

        // Su Windows 10 e su Windows 11 prima della 24H2 il bootstrapper vuole anche il DDLM del
        // runtime: un runtime messo da un'altra app (framework e Main senza DDLM) finisce qui.
        Program.Log($"Windows App Runtime {MinimumVersion} non trovato o non avviabile ({failure}, " +
            $"Windows {Environment.OSVersion.Version}).");

        // Una sola istanza ripara (dieci lanci insieme non devono aprire dieci dialoghi ne' scaricare
        // dieci volte): l'istanza singola dell'app (AppInstance) esiste solo dopo il bootstrap,
        // quindi qui serve un mutex suo. Chi aspetta non mostra niente: quando la prima ha finito
        // ritenta il bootstrap; se riesce prosegue (e passa la richiesta all'istanza principale come
        // sempre), altrimenti esce in silenzio.
        using var gate = RepairGate.Acquire();
        if (gate.Waited)
        {
            if (TryBootstrap(out failure))
            {
                Program.Log("Windows App Runtime pronto dopo la riparazione di un'altra istanza.");
                return true;
            }
            Program.Log($"Windows App Runtime ancora non avviabile ({failure}) dopo il tentativo di un'altra istanza: l'app si chiude.");
            return false;
        }

        // Un'altra istanza puo' averlo appena riparato fra il primo tentativo e il mutex.
        if (TryBootstrap(out failure))
            return true;

        if (!RuntimeRepairDialogs.AskInstall())
        {
            Program.Log("Riparazione del Windows App Runtime: Chiudi, l'app si chiude.");
            return false;
        }

        var started = DateTime.Now;
        var repair = new RuntimeRepair(RuntimeInstallerInfo.Current,
            RuntimeRepair.DefaultTempRoot(Program.Layout.DataDirectory), Program.Log);
        var outcome = RuntimeRepairDialogs.RunWithProgress(repair);
        Program.Log($"Riparazione del Windows App Runtime: {outcome} in {(DateTime.Now - started).TotalSeconds:0.0} s.");
        if (outcome == RepairOutcome.Cancelled)
            return false;

        if (outcome == RepairOutcome.Installed)
        {
            // Ritentato in questo processo, non con un riavvio: il bootstrapper incrementa il conto delle
            // inizializzazioni e fissa il suo stato solo a fine riuscita (MddBootstrap.cpp), quindi
            // dopo un fallimento il secondo tentativo riparte da capo; e la richiesta (file del menu,
            // ordine dei lanci) resta quella di questo processo, senza riscriverla su una riga di comando nuova.
            if (TryBootstrap(out failure))
            {
                Program.Log("Windows App Runtime pronto dopo l'installazione.");
                return true;
            }
            Program.Log($"Windows App Runtime installato ma il bootstrap fallisce ancora ({failure}).");
            outcome = RepairOutcome.InstallFailed;
        }

        RuntimeRepairDialogs.ShowError(RuntimeRepairTexts.MessageFor(outcome)!);
        return false;
    }

    private static bool TryBootstrap(out string failure)
    {
        var minVersion = new PackageVersion(Microsoft.WindowsAppSDK.Runtime.Version.UInt64);
#if DEBUG
        if (Environment.GetEnvironmentVariable(TestVariable) == "1")
        {
            minVersion = new PackageVersion(minVersion.Major, minVersion.Minor, ushort.MaxValue, 0);
            Program.Log($"{TestVariable}=1: chiedo il runtime {minVersion.Major}.{minVersion.Minor}.{minVersion.Build}.{minVersion.Revision}, che non c'e'.");
        }
#endif
        try
        {
            // Stessi argomenti dell'inizializzazione automatica di Microsoft (MddBootstrapAutoInitializer.cs),
            // ma InitializeOptions.None invece di OnNoMatch_ShowUI: nessun dialogo di Microsoft e
            // nessuna pagina web; la riparazione la fa l'app.
            if (Bootstrap.TryInitialize(
                    Microsoft.WindowsAppSDK.Release.MajorMinor,
                    Microsoft.WindowsAppSDK.Release.VersionTag,
                    minVersion,
                    Bootstrap.InitializeOptions.None,
                    out int hr))
            {
                failure = "";
                return true;
            }
            failure = $"0x{hr:X8}";
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            // Microsoft.WindowsAppRuntime.Bootstrap.dll mancante o non caricabile accanto all'exe.
            failure = $"{ex.GetType().Name}: {ex.Message}";
        }
        return false;
    }
}
