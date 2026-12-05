// Logica pura del menu del tasto destro (Fase 3). Questo file e ModelCatalog.cs sono compilati
// due volte: nel Core (net10, dove li provano i test) e nell'estensione (net48, dentro Esplora
// risorse). Quindi solo API presenti in entrambi: niente System.Text.Json (nell'estensione
// porterebbe DLL di sistema in conflitto dentro explorer.exe), niente string.Contains(char) e simili.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using static BackDropped.Core.Lang;

namespace BackDropped.Core;

/// <summary>Una voce di preset del sottomenu: la chiave per --preset e il testo mostrato.</summary>
public sealed class ShellMenuEntry
{
    public ShellMenuEntry(string preset, string text)
    {
        Preset = preset;
        Text = text;
    }

    public string Preset { get; }
    public string Text { get; }
}

/// <summary>Quando compare il menu e con quali testi.</summary>
public static class ShellMenu
{
    /// <summary>CLSID dell'estensione: lo stesso nell'attributo della classe COM e nella registrazione.</summary>
    public const string ClsidString = "CC3D1603-4079-4AE2-879A-0C43D90E1665";

    /// <summary>Nome della sottochiave sotto shellex\ContextMenuHandlers.</summary>
    public const string HandlerName = AppIdentity.Id;

    /// <summary>Classe COM dentro l'assembly dell'estensione.</summary>
    public const string ClassName = "BackDropped.ShellExtension.BackDroppedMenu";

    public static string ParentText => T("Rimuovi sfondo", "Remove background");
    public static string SettingsText => T("Impostazioni…", "Settings…");

    /// <summary>Le immagini che il motore apre (Pillow, con webp e libtiff: verificato nel venv).</summary>
    public static readonly IReadOnlyList<string> ImageExtensions =
        new[] { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff" };

    public static bool IsImage(string path)
    {
        string ext;
        try { ext = Path.GetExtension(path); }
        catch (ArgumentException) { return false; }
        return ImageExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Vero solo se TUTTI i percorsi sono immagini gestite e nessuno e' una cartella (una cartella
    /// puo' chiamarsi "album.jpg"). isDirectory e' l'unico accesso al disco, e si fa solo sui
    /// percorsi che hanno gia' passato il filtro delle estensioni.
    /// </summary>
    public static bool CanShow(IEnumerable<string> paths, Func<string, bool> isDirectory)
    {
        var list = paths.ToList();
        return list.Count > 0 && list.All(IsImage) && !list.Any(isDirectory);
    }

    /// <summary>Le tre voci di preset ("Qualità bassa/media/alta"): il modello si sceglie nelle Impostazioni, non compare nel menu.</summary>
    public static IReadOnlyList<ShellMenuEntry> PresetEntries() =>
        ModelCatalog.Presets.Select(p => new ShellMenuEntry(p.Key, p.Label)).ToList();
}

/// <summary>Cio' che il menu legge da removebg.settings.json.</summary>
public sealed class ShellSettingsValues
{
    public ShellSettingsValues(string menuIcons) => MenuIcons = menuIcons;

    /// <summary>"auto", "light" (icone chiare) o "dark" (icone scure).</summary>
    public string MenuIcons { get; }
}

/// <summary>
/// Legge il colore delle icone da removebg.settings.json con la stessa indulgenza della pagina
/// Impostazioni (<c>EngineSettings.LoadLenient</c>, un test le confronta): file assente o rotto
/// = predefinito, chiavi sbagliate ignorate. Non lancia mai.
/// </summary>
public static class ShellSettings
{
    /// <summary>Legge il file una volta sola. Non lancia mai.</summary>
    public static ShellSettingsValues ReadFile(string path)
    {
        try
        {
            return Parse(File.Exists(path) ? File.ReadAllText(path) : null);
        }
        catch (Exception)
        {
            return Parse(null);
        }
    }

    public static ShellSettingsValues Parse(string? json)
    {
        const string menuIcons = "auto";
        if (json is null) return new ShellSettingsValues(menuIcons);

        List<KeyValuePair<string, object?>>? root;
        try { root = MiniJson.Parse(json) as List<KeyValuePair<string, object?>>; }
        catch (FormatException) { return new ShellSettingsValues(menuIcons); }
        // Come JsonObject: un doppione esatto di chiave nella radice rende illeggibile tutto il file.
        if (root is null || HasDuplicateKeys(root)) return new ShellSettingsValues(menuIcons);

        foreach (var kv in root)
        {
            // La prima "MenuIcons" (maiuscole libere) con un valore ammesso vince.
            if (string.Equals(kv.Key, "MenuIcons", StringComparison.OrdinalIgnoreCase)
                && kv.Value is string v && v is "auto" or "light" or "dark")
                return new ShellSettingsValues(v);
        }
        return new ShellSettingsValues(menuIcons);
    }

    private static bool HasDuplicateKeys(List<KeyValuePair<string, object?>> obj)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return obj.Any(kv => !seen.Add(kv.Key));
    }
}

/// <summary>
/// JSON stretto (RFC 8259, come System.Text.Json senza opzioni: niente commenti ne' virgole in
/// coda). Oggetto = elenco di coppie (i doppioni restano visibili), array = List, stringa = string,
/// numero = double, true/false = bool, null = null. Errore = FormatException.
/// </summary>
internal sealed class MiniJson
{
    // System.Text.Json si ferma a 64 livelli: oltre, file illeggibile. Evita anche lo stack overflow.
    private const int MaxDepth = 64;

    private readonly string _s;
    private int _i;

    private MiniJson(string s) => _s = s;

    public static object? Parse(string s)
    {
        var p = new MiniJson(s);
        // Un BOM rimasto nel testo (ReadAllText lo toglie gia') vale come spazio, come per System.Text.Json.
        if (p._s.Length > 0 && p._s[0] == '﻿') p._i = 1;
        var value = p.Value(0);
        p.SkipWhitespace();
        if (p._i != p._s.Length) throw new FormatException("testo dopo il valore");
        return value;
    }

    private object? Value(int depth)
    {
        if (depth > MaxDepth) throw new FormatException("troppo annidato");
        SkipWhitespace();
        if (_i >= _s.Length) throw new FormatException("fine inattesa");
        switch (_s[_i])
        {
            case '{': return Object(depth);
            case '[': return Array(depth);
            case '"': return String();
            case 't': Literal("true"); return true;
            case 'f': Literal("false"); return false;
            case 'n': Literal("null"); return null;
            default: return Number();
        }
    }

    private List<KeyValuePair<string, object?>> Object(int depth)
    {
        var result = new List<KeyValuePair<string, object?>>();
        _i++;
        SkipWhitespace();
        if (Peek() == '}') { _i++; return result; }
        while (true)
        {
            SkipWhitespace();
            if (Peek() != '"') throw new FormatException("attesa una chiave");
            var key = String();
            SkipWhitespace();
            Expect(':');
            result.Add(new KeyValuePair<string, object?>(key, Value(depth + 1)));
            SkipWhitespace();
            var c = Next();
            if (c == '}') return result;
            if (c != ',') throw new FormatException("attesa , o }");
        }
    }

    private List<object?> Array(int depth)
    {
        var result = new List<object?>();
        _i++;
        SkipWhitespace();
        if (Peek() == ']') { _i++; return result; }
        while (true)
        {
            result.Add(Value(depth + 1));
            SkipWhitespace();
            var c = Next();
            if (c == ']') return result;
            if (c != ',') throw new FormatException("attesa , o ]");
        }
    }

    private string String()
    {
        Expect('"');
        var sb = new StringBuilder();
        while (true)
        {
            var c = Next();
            if (c == '"') return sb.ToString();
            if (c < 0x20) throw new FormatException("carattere di controllo in una stringa");
            if (c != '\\') { sb.Append(c); continue; }
            var e = Next();
            switch (e)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (_i + 4 > _s.Length) throw new FormatException("\\u troncato");
                    var code = 0;
                    for (var k = 0; k < 4; k++)
                    {
                        var h = _s[_i++];
                        var d = h >= '0' && h <= '9' ? h - '0'
                            : h >= 'a' && h <= 'f' ? h - 'a' + 10
                            : h >= 'A' && h <= 'F' ? h - 'A' + 10
                            : throw new FormatException("\\u non esadecimale");
                        code = code * 16 + d;
                    }
                    sb.Append((char)code);
                    break;
                default:
                    throw new FormatException("escape sconosciuto");
            }
        }
    }

    private double Number()
    {
        var start = _i;
        if (Peek() == '-') _i++;
        if (Peek() == '0') _i++;
        else if (IsDigit(Peek())) while (IsDigit(Peek())) _i++;
        else throw new FormatException("valore non valido");
        if (Peek() == '.')
        {
            _i++;
            if (!IsDigit(Peek())) throw new FormatException("cifre attese dopo il punto");
            while (IsDigit(Peek())) _i++;
        }
        if (Peek() is 'e' or 'E')
        {
            _i++;
            if (Peek() is '+' or '-') _i++;
            if (!IsDigit(Peek())) throw new FormatException("esponente senza cifre");
            while (IsDigit(Peek())) _i++;
        }
        return double.Parse(_s.Substring(start, _i - start), System.Globalization.CultureInfo.InvariantCulture);
    }

    private void Literal(string word)
    {
        if (string.CompareOrdinal(_s, _i, word, 0, word.Length) != 0) throw new FormatException("parola non valida");
        _i += word.Length;
    }

    private static bool IsDigit(char c) => c >= '0' && c <= '9';

    private char Peek() => _i < _s.Length ? _s[_i] : '\0';

    private char Next()
    {
        if (_i >= _s.Length) throw new FormatException("fine inattesa");
        return _s[_i++];
    }

    private void Expect(char c)
    {
        if (Next() != c) throw new FormatException($"atteso {c}");
    }

    private void SkipWhitespace()
    {
        while (_i < _s.Length && _s[_i] is ' ' or '\t' or '\n' or '\r') _i++;
    }
}

/// <summary>Il risultato di <see cref="ShellLaunch.Plan"/>: argomenti per l'exe ed eventuale elenco da scrivere.</summary>
public sealed class ShellLaunchPlan
{
    public ShellLaunchPlan(string arguments, string? listContent)
    {
        Arguments = arguments;
        ListContent = listContent;
    }

    /// <summary>Gli argomenti, senza l'exe.</summary>
    public string Arguments { get; }

    /// <summary>Null se i file stanno sulla riga di comando; altrimenti il contenuto UTF-8 dell'elenco.</summary>
    public string? ListContent { get; }
}

/// <summary>Come si lancia l'app: un solo processo con tutti i file (FileConverter).</summary>
public static class ShellLaunch
{
    /// <summary>Oltre questa lunghezza della riga di comando intera (exe compreso) si passa un elenco.</summary>
    public const int MaxCommandLineChars = 8000;

    /// <summary>
    /// Mette fra virgolette secondo le regole di CommandLineToArgvW: le barre rovesciate si
    /// raddoppiano solo prima di una virgoletta (anche quella di chiusura).
    /// </summary>
    public static string Quote(string arg)
    {
        var sb = new StringBuilder(arg.Length + 2).Append('"');
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
            }
            else
            {
                sb.Append('\\', backslashes).Append(c);
            }
            backslashes = 0;
        }
        return sb.Append('\\', backslashes * 2).Append('"').ToString();
    }

    /// <summary>La lunghezza di <see cref="Quote"/>(arg), senza costruire la stringa.</summary>
    public static int QuotedLength(string arg)
    {
        var length = 2;
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            length += c == '"' ? backslashes * 2 + 2 : backslashes + 1;
            backslashes = 0;
        }
        return length + backslashes * 2;
    }

    /// <summary>listPath: dove scrivere l'elenco se serve (lo sceglie il chiamante, si usa solo oltre la soglia).</summary>
    public static ShellLaunchPlan Plan(string exePath, string preset, IReadOnlyList<string> files, string listPath)
    {
        var head = "--preset " + preset;
        // Prima le lunghezze (come le darebbe Quote), fermandosi appena si supera la soglia: con migliaia
        // di file la riga intera si costruirebbe solo per buttarla.
        long length = QuotedLength(exePath) + 1 + head.Length + 1 + Math.Max(0, files.Count - 1);
        foreach (var f in files)
        {
            length += QuotedLength(f);
            if (length > MaxCommandLineChars) break;
        }
        if (length <= MaxCommandLineChars)
            return new ShellLaunchPlan(head + " " + string.Join(" ", files.Select(Quote)), null);

        var sb = new StringBuilder();
        foreach (var f in files) sb.Append(f).Append("\r\n");
        return new ShellLaunchPlan(head + " --input-files " + Quote(listPath), sb.ToString());
    }
}

/// <summary>
/// Gli elenchi temporanei passati all'app con --input-files. Li scrive l'estensione in una cartella
/// sua dentro %TEMP%; li cancella l'istanza principale dell'app appena li ha letti (solo quelli di
/// questa cartella e con questo nome: un elenco dell'utente non si tocca mai). Se l'app non arriva
/// a leggerli, l'estensione toglie quelli vecchi di un giorno alla scrittura successiva.
/// </summary>
public static class ShellHandoff
{
    private const string Prefix = "shell-elenco-";
    private const string Suffix = ".txt";

    public static string DefaultDirectory => Path.Combine(Path.GetTempPath(), AppIdentity.Id);

    public static string NewListPath(string directory) =>
        Path.Combine(directory, Prefix + Guid.NewGuid().ToString("N") + Suffix);

    public static bool IsHandoffList(string path, string directory)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(full);
            if (!string.Equals(dir, Path.GetFullPath(directory).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                return false;
            var name = Path.GetFileName(full);
            if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase))
                return false;
            var id = name.Substring(Prefix.Length, name.Length - Prefix.Length - Suffix.Length);
            return id.Length == 32 && id.All(Uri.IsHexDigit);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Cancella gli elenchi nostri citati dopo --input-files. Best effort: non lancia.</summary>
    public static void DeleteListsIn(IReadOnlyList<string> args, string directory)
    {
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] != "--input-files" || !IsHandoffList(args[i + 1], directory)) continue;
            try { File.Delete(args[i + 1]); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Toglie gli elenchi rimasti (app mai partita o chiusa prima di leggerli). Best effort.</summary>
    public static void SweepOld(string directory, TimeSpan olderThan)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (var path in Directory.GetFiles(directory, Prefix + "*" + Suffix))
            {
                if (!IsHandoffList(path, directory)) continue;
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > olderThan) File.Delete(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
