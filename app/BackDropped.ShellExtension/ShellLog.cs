using System.Text;

using BackDropped.Core;

namespace BackDropped.ShellExtension;

/// <summary>
/// Diario dell'estensione in %LOCALAPPDATA%\BackDropped\logs\shell.log: sempre scrivibile,
/// anche quando l'app sta in una cartella di sola lettura. Best effort: dentro Esplora risorse un
/// log che non si scrive non deve mai diventare un errore.
/// </summary>
internal static class ShellLog
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();

    internal static string Directory { get; set; } = Path.Combine(
        AppLayout.DefaultDataDirectory, "logs");

    public static void Info(string message) => Write(message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERRORE " + message + (ex is null ? "" : ": " + ex));

    private static void Write(string message)
    {
        try
        {
            var path = Path.Combine(Directory, "shell.log");
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{System.Diagnostics.Process.GetCurrentProcess().Id}] {message}{Environment.NewLine}";
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Directory);
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    var old = Path.Combine(Directory, "shell.old.log");
                    File.Delete(old);
                    File.Move(path, old);
                }
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
        }
        catch (Exception)
        {
            // Disco pieno, file tenuto da un altro explorer.exe: si rinuncia.
        }
    }
}
