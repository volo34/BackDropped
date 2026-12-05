using BackDropped.Core;

namespace BackDropped;

/// <summary>
/// Il menu del tasto destro visto dall'app (Fase 3): registrazione per utente delle DLL in shell\
/// accanto all'exe, da riga di comando (--register-shell-extension / --unregister-shell-extension)
/// o dall'interruttore della pagina Impostazioni.
/// </summary>
internal static class ShellIntegration
{
    public const string RegisterOption = "--register-shell-extension";
    public const string UnregisterOption = "--unregister-shell-extension";

    private static string SourceDirectory => Path.Combine(AppContext.BaseDirectory, "shell");
    private static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "BackDropped.exe");

    public static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count == 1 && args[0] is RegisterOption or UnregisterOption;

    /// <summary>Esegue il comando senza aprire finestre; 0 se riuscito, 1 se no (il motivo e' in app.log).</summary>
    public static int Run(string option)
    {
        try
        {
            if (option == RegisterOption) Register();
            else Unregister();
            return 0;
        }
        catch (Exception ex)
        {
            Program.Log($"{option} non riuscito: {ex.Message}");
            return 1;
        }
    }

    public static ShellRegistrationState State()
    {
        var reg = ShellRegistration.ForCurrentUser();
        return reg.State(SourceDirectory, ExePath);
    }

    public static void Register()
    {
        ShellRegistration.ForCurrentUser().Register(SourceDirectory, ExePath);
        ShellRegistration.NotifyShell();
        Program.Log($"Menu del tasto destro registrato per {ExePath}.");
    }

    /// <summary>
    /// All'avvio: se il menu l'aveva registrato questo exe e le DLL nel frattempo sono cambiate
    /// (aggiornamento, ricompilazione), la registrazione si rifa' da sola. Mai un errore all'utente.
    /// </summary>
    public static void RefreshIfStale()
    {
        try
        {
            if (ShellRegistration.ForCurrentUser().RefreshIfStale(SourceDirectory, ExePath))
            {
                ShellRegistration.NotifyShell();
                Program.Log("Menu del tasto destro aggiornato alla versione di questo exe.");
            }
        }
        catch (Exception ex)
        {
            Program.Log($"Aggiornamento del menu del tasto destro non riuscito: {ex.Message}");
        }
    }

    public static void Unregister()
    {
        ShellRegistration.ForCurrentUser().Unregister();
        ShellRegistration.NotifyShell();
        Program.Log("Menu del tasto destro tolto.");
    }
}
