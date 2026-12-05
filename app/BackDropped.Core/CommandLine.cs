using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using static BackDropped.Core.Lang;

namespace BackDropped.Core;

public sealed record LaunchRequest(string Preset, IReadOnlyList<string> Files);

// Il messaggio viene mostrato all'utente: breve e concreto, in italiano e in inglese (Lang.T).
// Con un'eccezione di sistema dietro, il testo tecnico sta in InnerException (lo scrive nel log chi la riceve).
public sealed class CommandLineException(string message, Exception? inner = null) : Exception(message, inner);

public static class CommandLine
{
    public static IReadOnlySet<string> Presets { get; } =
        new HashSet<string>(["veloce", "normale", "massima"], StringComparer.Ordinal);

    // Nell'ordine logico, con il nome visibile della qualita' (ModelCatalog.QualityName).
    private static string PresetValues =>
        string.Join(", ", new[] { "veloce", "normale", "massima" }.Select(p => $"{p} ({ModelCatalog.QualityName(p)})"));

    /// <summary>Lancio senza argomenti: apre solo la finestra (niente errore). Con argomenti sbagliati l'errore resta.</summary>
    public static bool IsBareLaunch(IReadOnlyList<string> args) => args.Count == 0;

    public static LaunchRequest Parse(IReadOnlyList<string> args)
    {
        string? preset = null;
        var raw = new List<string>();

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--preset":
                    preset = NextValue(args, ref i, arg);
                    break;
                case "--input-files":
                    raw.AddRange(ReadList(NextValue(args, ref i, arg)));
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                        throw new CommandLineException(T($"Opzione non riconosciuta: {arg}.", $"Unknown option: {arg}."));
                    raw.Add(arg);
                    break;
            }
        }

        if (preset is null)
            throw new CommandLineException(T($"Manca --preset. Valori ammessi: {PresetValues}.", $"Missing --preset. Allowed values: {PresetValues}."));
        if (!Presets.Contains(preset))
            throw new CommandLineException(T($"Valore di --preset non valido: \"{preset}\". Valori ammessi: {PresetValues}.", $"Invalid --preset value: \"{preset}\". Allowed values: {PresetValues}."));

        // Percorsi assoluti: il motore parte con un'altra cartella corrente.
        // Su Windows i percorsi non distinguono maiuscole, quindi i duplicati si tolgono cosi'.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        foreach (var path in raw)
        {
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new CommandLineException(T($"Percorso non valido: \"{path}\".", $"Invalid path: \"{path}\"."));
            }
            if (seen.Add(full)) files.Add(full);
        }

        if (files.Count == 0)
            throw new CommandLineException(T("Nessuna foto da elaborare. Indica uno o più file, oppure --input-files seguito da un file di elenco.", "No photos to process. Specify one or more files, or --input-files followed by a list file."));

        return new LaunchRequest(preset, files);
    }

    private static string NextValue(IReadOnlyList<string> args, ref int i, string option)
    {
        if (i + 1 >= args.Count)
            throw new CommandLineException(T($"Manca il valore dopo {option}.", $"Missing value after {option}."));
        return args[++i];
    }

    private static IEnumerable<string> ReadList(string listPath)
    {
        string[] lines;
        try
        {
            // UTF-8 con o senza BOM: StreamReader lo riconosce e lo scarta.
            lines = File.ReadAllLines(listPath, new UTF8Encoding(false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new CommandLineException(T($"Impossibile leggere l'elenco dei file \"{listPath}\". Dettagli nel log.", $"Can't read the file list \"{listPath}\". See the log for details."), e);
        }
        return lines.Select(l => l.Trim()).Where(l => l.Length > 0);
    }

    // Stessa tokenizzazione di Windows (apici, backslash, virgolette): meglio non reinventarla.
    public static string[] Split(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out var count);
        if (argv == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var result = new string[count];
            for (var i = 0; i < count; i++)
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
            return result;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    // Con un avvio reindirizzato il primo token e' il nostro stesso exe: non e' un argomento.
    // Da cmd puo' essere scritto senza ".exe" ("...\BackDropped --preset ..."), quindi il
    // confronto si fa anche sul nome senza estensione.
    public static IReadOnlyList<string> StripExecutable(IReadOnlyList<string> tokens)
    {
        if (tokens.Count > 0 && Environment.ProcessPath is { } self)
        {
            var first = Path.GetFileName(tokens[0]);
            if (string.Equals(first, Path.GetFileName(self), StringComparison.OrdinalIgnoreCase)
                || string.Equals(first, Path.GetFileNameWithoutExtension(self), StringComparison.OrdinalIgnoreCase))
                return tokens.Skip(1).ToList();
        }
        return tokens;
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
