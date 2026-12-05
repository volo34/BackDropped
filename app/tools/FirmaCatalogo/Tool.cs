using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BackDropped.Core;

namespace FirmaCatalogo;

/// <summary>
/// FirmaCatalogo: firma del catalogo dei modelli (spec Fase 2e §3).
/// <code>
///   FirmaCatalogo genera-chiavi [--privata &lt;file&gt;] [--pubblica &lt;file&gt;] [--ruota-chiave]
///   FirmaCatalogo firma &lt;catalogo.json&gt; [--privata &lt;file&gt;] [--pubblica &lt;file&gt;]
///   FirmaCatalogo verifica &lt;catalogo.json&gt; [--pubblica &lt;file&gt;]
/// </code>
/// Predefiniti: la privata in %USERPROFILE%\.removebg\firma-catalogo-privata.pem (mai nel
/// repository: lo strumento rifiuta di scriverla dentro una cartella di git), la pubblica in
/// catalogo\chiave-pubblica.pem del repository in cui si lancia lo strumento.
///
/// Regole di sicurezza:
/// <list type="bullet">
/// <item>la coppia di chiavi e' una sola: «genera-chiavi» rifiuta se esiste gia' la pubblica o la
/// privata; solo «--ruota-chiave» la sostituisce (con avviso: le app gia' installate rifiuteranno ogni
/// catalogo nuovo) e prima copia la privata vecchia in «.bak-&lt;data&gt;»;</item>
/// <item>«firma» rifiuta un file con CR (fine riga di Windows): si firmano i byte che GitHub serve,
/// cioe' il blob con LF (.gitattributes: -text);</item>
/// <item>«firma» rifiuta un «numero» non piu' grande di quello gia' firmato (registro accanto alla
/// chiave privata, firma-catalogo-registro.txt) o di quello nel commit HEAD, salvo rifirmare
/// esattamente gli stessi byte; rifiuta anche un «aggiornato» oltre domani.</item>
/// </list>
/// </summary>
public static class Tool
{
    private const string Usage = """
        Uso:
          FirmaCatalogo genera-chiavi [--privata <file>] [--pubblica <file>] [--ruota-chiave]
          FirmaCatalogo firma <catalogo.json> [--privata <file>] [--pubblica <file>]
          FirmaCatalogo verifica <catalogo.json> [--pubblica <file>]
        """;

    public const string LedgerFile = "firma-catalogo-registro.txt";

    public static string DefaultPrivate => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".removebg", "firma-catalogo-privata.pem");

    public static int Run(string[] args, TextWriter? output = null, TextWriter? error = null)
    {
        var o = output ?? Console.Out;
        var e = error ?? Console.Error;
        try
        {
            if (args.Length == 0) return Fail(e, Usage, 2);
            var options = ParseOptions(args.Skip(1).ToArray(), out var positional);
            return args[0] switch
            {
                "genera-chiavi" when positional.Count == 0 => GenerateKeys(options, o, e),
                "firma" when positional.Count == 1 => Sign(positional[0], options, o, e),
                "verifica" when positional.Count == 1 => Verify(positional[0], options, o),
                _ => Fail(e, Usage, 2),
            };
        }
        catch (ArgumentException ex)
        {
            return Fail(e, $"{ex.Message}\n{Usage}", 2);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CatalogException or CryptographicException)
        {
            return Fail(e, $"Errore: {ex.Message}", 1);
        }
    }

    private static Dictionary<string, string?> ParseOptions(string[] args, out List<string> positional)
    {
        var options = new Dictionary<string, string?>();
        positional = [];
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--ruota-chiave") options[a] = null;
            else if (a is "--privata" or "--pubblica")
            {
                if (i + 1 >= args.Length) throw new ArgumentException($"manca il file dopo {a}");
                options[a] = args[++i];
            }
            else if (a.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"opzione sconosciuta: {a}");
            else positional.Add(a);
        }
        return options;
    }

    private static int GenerateKeys(Dictionary<string, string?> options, TextWriter o, TextWriter e)
    {
        var privatePath = Path.GetFullPath(options.GetValueOrDefault("--privata") ?? DefaultPrivate);
        var publicPath = Path.GetFullPath(options.GetValueOrDefault("--pubblica") ?? RepoPublicKey()
            ?? throw new ArgumentException("lancia lo strumento dentro il repository o indica --pubblica"));
        var rotate = options.ContainsKey("--ruota-chiave");

        if (GitRoot(Path.GetDirectoryName(privatePath)!) is { } repo)
            return Fail(e, $"Rifiutato: la chiave privata finirebbe dentro il repository {repo}. Scegli una cartella fuori (predefinita: {DefaultPrivate}).", 1);
        if (!rotate && (File.Exists(publicPath) || File.Exists(privatePath)))
            return Fail(e, $"Rifiutato: la coppia di chiavi esiste già ({(File.Exists(publicPath) ? publicPath : privatePath)}). "
                + "La chiave pubblica è dentro le app già installate: con una coppia nuova rifiuterebbero ogni catalogo futuro "
                + $"finché non vengono reinstallate. Per firmare su questo PC copia la chiave privata in {privatePath}. "
                + "Solo per sostituire davvero la coppia (chiave compromessa): --ruota-chiave.", 1);

        if (rotate)
        {
            e.WriteLine("ATTENZIONE: rotazione della chiave di firma del catalogo. Le app già installate rifiuteranno "
                + "ogni catalogo firmato con la chiave nuova finché non saranno aggiornate a una versione con la nuova chiave pubblica.");
            if (File.Exists(privatePath))
            {
                var backup = $"{privatePath}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
                File.Copy(privatePath, backup);
                e.WriteLine($"Chiave privata precedente salvata in {backup}");
            }
        }

        var (privatePem, publicPem) = CatalogSignature.GenerateKeys();
        Directory.CreateDirectory(Path.GetDirectoryName(privatePath)!);
        WriteAtomic(privatePath, privatePem + "\n");
        Directory.CreateDirectory(Path.GetDirectoryName(publicPath)!);
        WriteAtomic(publicPath, publicPem + "\n");
        o.WriteLine($"Chiave privata: {privatePath} (non condividerla, non metterla nel repository; tienine una copia fuori da questo PC)");
        o.WriteLine($"Chiave pubblica: {publicPath}");
        return 0;
    }

    private static int Sign(string catalogPath, Dictionary<string, string?> options, TextWriter o, TextWriter e)
    {
        var privatePath = Path.GetFullPath(options.GetValueOrDefault("--privata") ?? DefaultPrivate);
        if (!File.Exists(privatePath))
            return Fail(e, $"Chiave privata non trovata in {privatePath}. Copiala qui dal PC dove è stata generata: "
                + "la coppia di chiavi è una sola, e una chiave nuova farebbe rifiutare i cataloghi a tutte le app già installate. "
                + "«genera-chiavi» serve solo la prima volta.", 1);

        var data = File.ReadAllBytes(catalogPath);
        if (Array.IndexOf(data, (byte)'\r') >= 0)
            return Fail(e, "Rifiutato: il file contiene fine riga di Windows (CR). Si firmano i byte che il server pubblica, "
                + "cioè il file con soli LF: controlla .gitattributes (-text) e riprendi il file dal repository. Non firmato.", 1);

        // Non si firma un catalogo che l'app rifiuterebbe comunque.
        var catalog = Catalog.Parse(Encoding.UTF8.GetString(data));
        if (catalog.MissingDefaults() is { Count: > 0 } missing)
            return Fail(e, $"Il catalogo non propone i modelli predefiniti delle qualità: {string.Join(", ", missing)}. Non firmato.", 1);
        if (catalog.Number < 1)
            return Fail(e, "Il catalogo non ha «numero» (intero da 1 in su, da aumentare a ogni pubblicazione). Non firmato.", 1);
        if (catalog.Updated > DateOnly.FromDateTime(DateTime.Today).AddDays(1))
            return Fail(e, $"La data «aggiornato» ({catalog.Updated:yyyy-MM-dd}) è nel futuro. Non firmato.", 1);

        var sha = Convert.ToHexString(SHA256.HashData(data));
        var ledger = Path.Combine(Path.GetDirectoryName(privatePath)!, LedgerFile);
        foreach (var (number, hash, where) in KnownCatalogs(ledger, catalogPath))
        {
            if (catalog.Number < number || catalog.Number == number && hash != sha)
                return Fail(e, $"Rifiutato: «numero» {catalog.Number} non è più grande di quello di un catalogo già "
                    + $"{where} (numero {number}). Ogni catalogo pubblicato deve avere un numero più grande: "
                    + "le app non adottano un numero uguale o minore. Non firmato.", 1);
        }

        var privatePem = File.ReadAllText(privatePath);
        if ((options.GetValueOrDefault("--pubblica") ?? RepoPublicKey()) is { } publicPath && File.Exists(publicPath)
            && !SameKey(File.ReadAllText(publicPath), CatalogSignature.PublicFromPrivate(privatePem)))
            return Fail(e, $"La chiave privata non corrisponde a {publicPath}: l'app rifiuterebbe la firma. Non firmato.", 1);

        var sigPath = catalogPath + ".sig";
        WriteAtomic(sigPath, CatalogSignature.Sign(data, privatePem) + "\n");
        File.AppendAllText(ledger, $"{catalog.Number} {sha} {DateTime.Now:yyyy-MM-dd HH:mm}\n");
        o.WriteLine($"Firmato: {sigPath} (numero {catalog.Number}, {catalog.Models.Count} modelli, aggiornato il {catalog.Updated:yyyy-MM-dd})");
        return 0;
    }

    // I cataloghi gia' firmati da questa chiave (registro) e quello nel commit HEAD del repository.
    private static IEnumerable<(int Number, string Sha, string Where)> KnownCatalogs(string ledger, string catalogPath)
    {
        if (File.Exists(ledger))
        {
            foreach (var line in File.ReadAllLines(ledger))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    yield return (n, parts[1], "firmato");
            }
        }
        if (HeadBlob(catalogPath) is { } blob)
        {
            Catalog? head = null;
            try { head = Catalog.Parse(Encoding.UTF8.GetString(blob)); }
            catch (CatalogException) { }
            if (head is not null)
                yield return (head.Number, Convert.ToHexString(SHA256.HashData(blob)), "nel commit HEAD");
        }
    }

    private static byte[]? HeadBlob(string path)
    {
        var full = Path.GetFullPath(path);
        if (GitRoot(Path.GetDirectoryName(full)!) is null) return null;
        try
        {
            var psi = new ProcessStartInfo("git", $"show \"HEAD:./{Path.GetFileName(full)}\"")
            {
                WorkingDirectory = Path.GetDirectoryName(full)!,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            using var ms = new MemoryStream();
            p.StandardOutput.BaseStream.CopyTo(ms);
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? ms.ToArray() : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static int Verify(string catalogPath, Dictionary<string, string?> options, TextWriter o)
    {
        var publicPath = options.GetValueOrDefault("--pubblica") ?? RepoPublicKey()
            ?? throw new ArgumentException("lancia lo strumento dentro il repository o indica --pubblica");
        var ok = CatalogSignature.Verify(File.ReadAllBytes(catalogPath), File.ReadAllText(catalogPath + ".sig"), File.ReadAllText(publicPath));
        o.WriteLine(ok ? "Firma valida." : "Firma NON valida.");
        return ok ? 0 : 1;
    }

    private static bool SameKey(string a, string b) =>
        string.Equals(a.ReplaceLineEndings("\n").Trim(), b.ReplaceLineEndings("\n").Trim(), StringComparison.Ordinal);

    private static string? RepoPublicKey() =>
        GitRoot(Environment.CurrentDirectory) is { } root ? Path.Combine(root, "catalogo", "chiave-pubblica.pem") : null;

    // .git e' una cartella nel clone principale e un file in un worktree.
    private static string? GitRoot(string start)
    {
        for (var d = new DirectoryInfo(start); d is not null; d = d.Parent)
        {
            var git = Path.Combine(d.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git)) return d.FullName;
        }
        return null;
    }

    private static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text.ReplaceLineEndings("\n"), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static int Fail(TextWriter e, string message, int code)
    {
        e.WriteLine(message);
        return code;
    }
}
