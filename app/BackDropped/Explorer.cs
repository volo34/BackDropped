using System.Runtime.InteropServices;
using static BackDropped.Core.Lang;

namespace BackDropped;

/// <summary>
/// Apre Esplora file con un file selezionato, chiedendolo alla shell. Mai
/// <c>Process.Start("explorer.exe")</c>: l'app vive in un Job Object con KILL_ON_JOB_CLOSE e ogni
/// processo figlio verrebbe ucciso alla chiusura dell'app, finestra di Esplora compresa (R6).
/// Con SHOpenFolderAndSelectItems la finestra la apre la shell, fuori dal nostro job.
/// </summary>
internal static class Explorer
{
    /// <summary>Restituisce null se riuscito, altrimenti il motivo per l'utente.</summary>
    public static string? ShowFile(string path)
    {
        if (!File.Exists(path)) return NotFound(path);

        var pidl = ILCreateFromPathW(path);
        if (pidl == IntPtr.Zero) return T($"Impossibile aprire Esplora file: il percorso {path} non è valido.", $"Can't open File Explorer: the path {path} isn't valid.");
        try
        {
            // cidl = 0: pidl indica l'elemento stesso, la shell apre la sua cartella e lo seleziona.
            var hr = SHOpenFolderAndSelectItems(pidl, 0, null, 0);
            return hr < 0 ? T($"Esplora file non si è aperto (codice errore 0x{hr:X8}). Riprova.", $"File Explorer didn't open (error code 0x{hr:X8}). Try again.") : null;
        }
        finally
        {
            ILFree(pidl);
        }
    }

    /// <summary>
    /// Apre una cartella in Esplora file, sempre chiedendolo alla shell (stessa ragione di
    /// <see cref="ShowFile"/>). Se la cartella non esiste ancora (i log nascono al primo lotto) la crea.
    /// Restituisce null se riuscito, altrimenti il motivo per l'utente.
    /// </summary>
    public static async Task<string?> OpenFolderAsync(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            return await Windows.System.Launcher.LaunchFolderPathAsync(path)
                ? null
                : T($"Esplora file non ha aperto la cartella {path}.", $"File Explorer didn't open the folder {path}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log($"Cartella {path} non aperta: {ex}");
            return T($"Impossibile aprire la cartella {path}. Dettagli nel log.", $"Can't open the folder {path}. See the log for details.");
        }
    }

    /// <summary>
    /// Apre un file con il programma predefinito, chiedendolo alla shell (<c>Launcher</c>, niente processo
    /// figlio: stessa ragione di <see cref="ShowFile"/>). Se non c'e' un programma per quel tipo (un .log
    /// senza associazione) lo mostra in Esplora file. Restituisce null se riuscito, altrimenti il motivo.
    /// </summary>
    public static async Task<string?> OpenFileAsync(string path)
    {
        if (!File.Exists(path)) return NotFound(path);
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            if (await Windows.System.Launcher.LaunchFileAsync(file)) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            // Si ripiega sulla selezione in Esplora file qui sotto.
        }
        return ShowFile(path);
    }

    private static string NotFound(string path) => T(
        $"Impossibile trovare {Path.GetFileName(path)}. Potrebbe essere stato spostato o eliminato.",
        $"Can't find {Path.GetFileName(path)}. It may have been moved or deleted.");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr[]? apidl, uint dwFlags);
}
