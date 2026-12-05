using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using static BackDropped.Core.Lang;

namespace BackDropped.Core;

/// <summary>
/// Il file delle impostazioni e' illeggibile o ha un valore non ammesso. <see cref="Exception.Message"/> e' gia' per
/// l'utente (breve, con «Dettagli nel log.»); il testo tecnico e il percorso stanno in <see cref="LogText"/>, da
/// scrivere nel log dell'app da chi riceve l'eccezione.
/// </summary>
public sealed class SettingsFileException(string settingsPath, Exception inner)
    : InvalidOperationException(UserMessage, inner)
{
    public static string UserMessage => T("Errore nel file di configurazione. Dettagli nel log.", "Error in the configuration file. See the log for details.");

    public string SettingsPath { get; } = settingsPath;

    /// <summary>Per il log: il file e il motivo tecnico.</summary>
    public string LogText => $"File delle impostazioni non valido ({SettingsPath}): {InnerException?.Message}";
}

/// <summary>Come lanciare il motore: interprete Python, argomenti, cartella dei log e cartella di lavoro.</summary>
public sealed record EngineSettings(string PythonPath, IReadOnlyList<string> EngineArgs, string LogDirectory, string WorkingDirectory)
{
    /// <summary>Solo i preset con un modello diverso dal predefinito (assente = predefinito).</summary>
    public IReadOnlyDictionary<string, string> Models { get; init; } = new Dictionary<string, string>();

    /// <summary>"auto" (predefinito) o "cpu".</summary>
    public string Device { get; init; } = "auto";

    /// <summary>
    /// Colore delle icone del menu del tasto destro (Fase 3): "auto" (segue il tema delle app di
    /// Windows), "light" (icone chiare, per menu scuri) o "dark" (icone scure, per menu chiari).
    /// </summary>
    public string MenuIcons { get; init; } = "auto";

    public static bool IsMenuIconsValue(string? value) => value is "auto" or "light" or "dark";

    /// <summary>
    /// Indirizzo del catalogo dei modelli online (Fase 2e): accanto si legge la firma
    /// (<c>&lt;indirizzo&gt;.sig</c>). Senza la chiave nel file vale <see cref="DefaultCatalogUrl"/>;
    /// vuoto = controllo disattivato (niente rete). Solo https, o file per le prove.
    /// </summary>
    public string CatalogUrl { get; init; } = DefaultCatalogUrl;

    /// <summary>Il catalogo firmato pubblicato nel repository del progetto.</summary>
    public const string DefaultCatalogUrl = "https://raw.githubusercontent.com/volo34/BackDropped/main/removebg/catalogo.json";

    public static bool IsCatalogUrlValue(string? value) =>
        value is not null && (value.Length == 0
            || Uri.TryCreate(value, UriKind.Absolute, out var u) && !u.IsUnc && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeFile));

    /// <summary>
    /// Il catalogo da passare al motore con --catalogo; null = quello del motore stesso. Non sta nel
    /// file: lo decide l'app (<see cref="CatalogStore"/>) a ogni lettura.
    /// </summary>
    public string? CatalogPath { get; init; }

    /// <summary>
    /// Le qualita' con un modello scelto nel file che il catalogo attuale non propone piu' (nome ben
    /// formato, ma ritirato o non ancora arrivato): per elaborare vale il predefinito della qualita'.
    /// Il file non si riscrive, cosi' un catalogo che rimette il modello riporta la scelta da sola.
    /// </summary>
    public IReadOnlyDictionary<string, string> RetiredModels { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// «Usa la scheda anche se ha poca memoria» (chiave ForzaGpu, Fase 5): con Device auto il motore
    /// riceve --device cuda --forza-gpu. Nel file e' la scelta dell'utente; l'app la tiene solo se il
    /// supporto NVIDIA e' installato (vedi App).
    /// </summary>
    public bool ForceGpu { get; init; }

    /// <summary>Controllo delle versioni nuove in Informazioni (chiave ControllaVersioni, predefinito vero).</summary>
    public bool CheckUpdates { get; init; } = true;

    /// <summary>
    /// Valore di NUMBA_CACHE_DIR per i processi del motore (vedi <see cref="AppLayout.NumbaCacheDirectory"/>);
    /// null = non impostarlo. Non sta nel file: lo decide il layout.
    /// </summary>
    public string? NumbaCacheDirectory { get; init; }

    public string ModelFor(string preset) =>
        Models.TryGetValue(preset, out var m) ? m : ModelCatalog.DefaultModels.GetValueOrDefault(preset, "");

    /// <summary>Variabile d'ambiente con il Python di sviluppo da usare (vince sulla ricerca).</summary>
    public const string DevPythonVariable = "BACKDROPPED_DEV_PYTHON";

    /// <summary>Il venv di sviluppo, relativo alla radice del repository.</summary>
    public static readonly string DevPythonRelativePath = Path.Combine("bakeoff", ".venv", "Scripts", "python.exe");

    /// <summary>Il Python di sviluppo (app non installata): vedi <see cref="FindDevelopmentPython"/>.</summary>
    public static string DefaultPythonPath =>
        FindDevelopmentPython(Environment.GetEnvironmentVariable, AppContext.BaseDirectory);

    /// <summary>
    /// <see cref="DevPythonVariable"/> se impostata (resa assoluta); altrimenti bakeoff\.venv\Scripts\python.exe
    /// nella radice del repository, cioe' la prima cartella con .git (cartella, o file nelle worktree) risalendo
    /// da <paramref name="startDirectory"/> (l'exe sta sotto app\...\bin\ nel repository). Un venv in altre
    /// cartelle, sotto o sopra la radice, non si usa; senza nessuna radice nemmeno. Se non c'e' resta un percorso
    /// ASSOLUTO sotto <paramref name="startDirectory"/>, che non esiste: l'avvio del motore dira'
    /// «Python non trovato in …». Mai un percorso relativo, che si risolverebbe contro la cartella corrente
    /// (col menu del tasto destro e' quella dell'utente: partirebbe un python.exe messo li').
    /// </summary>
    public static string FindDevelopmentPython(Func<string, string?> env, string startDirectory)
    {
        if (env(DevPythonVariable) is { Length: > 0 } fromEnv) return Path.GetFullPath(fromEnv);
        var start = Path.GetFullPath(startDirectory);
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            var git = Path.Combine(dir.FullName, ".git");
            if (!Directory.Exists(git) && !File.Exists(git)) continue;
            var candidate = Path.Combine(dir.FullName, DevPythonRelativePath);
            if (File.Exists(candidate)) return candidate;
            break;
        }
        return Path.Combine(start, DevPythonRelativePath);
    }

    // -P (Python >= 3.11): la cartella corrente non entra in sys.path. Con "python -m" ci
    // finirebbe per prima, e un json.py o una cartella numpy\ li' oscurerebbero i moduli veri.
    // Il motore si trova lo stesso: e' installato nel venv (pip install -e).
    private static readonly string[] DefaultEngineArgs = ["-P", "-m", "removebg"];

    private static readonly JsonSerializerOptions Options = new()
    {
        // Chi scrive il file a mano non deve indovinare le maiuscole; un campo sconosciuto
        // invece e' quasi sempre un refuso, e ignorarlo farebbe usare in silenzio il valore predefinito.
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed class FileFormat
    {
        public string? PythonPath { get; set; }
        public string[]? EngineArgs { get; set; }
        public string? LogDirectory { get; set; }
        public string? WorkingDirectory { get; set; }
        public Dictionary<string, string>? Models { get; set; }
        public string? Device { get; set; }
        public string? MenuIcons { get; set; }
        public string? CatalogUrl { get; set; }
        public bool? ForzaGpu { get; set; }
        public bool? ControllaVersioni { get; set; }
    }

    /// <summary>
    /// File JSON con i soli campi da sovrascrivere. File assente = valori predefiniti;
    /// file illeggibile o con un campo sconosciuto = eccezione con il percorso: un file rotto
    /// non va ignorato in silenzio, l'utente penserebbe di usare un Python che invece non viene usato.
    /// La cartella di lavoro predefinita e' quella del file stesso (accanto all'exe), mai quella
    /// da cui l'app e' stata lanciata (spec §4.4).
    /// </summary>
    public static EngineSettings Load(string settingsPath, string defaultLogDirectory, Catalog catalog) =>
        Load(settingsPath, DevelopmentDefaults(settingsPath, defaultLogDirectory), catalog);

    /// <summary>
    /// I predefiniti dove l'app si trova (Fase 5): installata, il Python del runtime e il motore in
    /// engine\; in sviluppo come prima (Python di sviluppo, cartella dell'exe).
    /// </summary>
    public static EngineSettings DefaultsFor(AppLayout layout) =>
        new(layout.PythonPath ?? DefaultPythonPath, DefaultEngineArgs, layout.LogDirectory, layout.WorkingDirectory)
        {
            NumbaCacheDirectory = layout.NumbaCacheDirectory,
        };

    private static EngineSettings DevelopmentDefaults(string settingsPath, string defaultLogDirectory) =>
        new(DefaultPythonPath, DefaultEngineArgs, defaultLogDirectory, Path.GetDirectoryName(Path.GetFullPath(settingsPath))!);

    /// <summary>Come sopra, con i predefiniti dati (di solito <see cref="DefaultsFor"/>).</summary>
    public static EngineSettings Load(string settingsPath, EngineSettings defaults, Catalog catalog)
    {
        if (!File.Exists(settingsPath))
            return defaults;

        try
        {
            var f = JsonSerializer.Deserialize<FileFormat>(File.ReadAllText(settingsPath), Options)
                ?? throw new JsonException("il file è vuoto");
            var models = new Dictionary<string, string>();
            var retired = new Dictionary<string, string>();
            foreach (var (preset, model) in f.Models ?? [])
            {
                if (!ModelCatalog.DefaultModels.ContainsKey(preset))
                    throw new JsonException($"qualità sconosciuta in «Models»: {preset}");
                // Un valore malformato e' un errore del file; un nome ben formato che il catalogo non
                // propone (review I3) vale il predefinito e non blocca le foto.
                if (!Catalog.IsWellFormedKey(model))
                    throw new JsonException($"nome di modello non valido per la qualità {ModelCatalog.QualityName(preset)}: {model}");
                if (catalog.IsChoice(model)) models[preset] = model;
                else retired[preset] = model;
            }
            var device = f.Device ?? "auto";
            if (device is not ("auto" or "cpu"))
                throw new JsonException($"il valore di «Device» deve essere auto o cpu (trovato: {device})");
            var menuIcons = f.MenuIcons ?? "auto";
            if (!IsMenuIconsValue(menuIcons))
                throw new JsonException($"il valore di «MenuIcons» deve essere auto, light o dark (trovato: {menuIcons})");
            var catalogUrl = f.CatalogUrl ?? DefaultCatalogUrl;
            if (!IsCatalogUrlValue(catalogUrl))
                throw new JsonException($"il valore di «CatalogUrl» deve essere vuoto o un indirizzo https (trovato: {catalogUrl})");
            return new EngineSettings(
                f.PythonPath ?? defaults.PythonPath,
                f.EngineArgs ?? defaults.EngineArgs,
                f.LogDirectory ?? defaults.LogDirectory,
                f.WorkingDirectory ?? defaults.WorkingDirectory)
            {
                Models = models,
                RetiredModels = retired,
                Device = device,
                MenuIcons = menuIcons,
                CatalogUrl = catalogUrl,
                ForceGpu = f.ForzaGpu ?? false,
                CheckUpdates = f.ControllaVersioni ?? true,
                NumbaCacheDirectory = defaults.NumbaCacheDirectory,
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new SettingsFileException(settingsPath, ex);
        }
    }

    /// <summary>
    /// Riporta il file ai valori predefiniti, in modo atomico (.tmp + replace): un oggetto vuoto, che e' come
    /// se il file mancasse (<see cref="Load(string, EngineSettings, Catalog)"/> usa i predefiniti). Prima il file
    /// attuale si copia in <c>&lt;nome&gt;.bak</c> (un .bak precedente si sovrascrive): un errore di battitura in
    /// un file modificato a mano non fa perdere le altre impostazioni. Se la copia non riesce, il file non si tocca.
    /// </summary>
    public static void ResetFile(string settingsPath)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(settingsPath)) is { } dir) Directory.CreateDirectory(dir);
        if (File.Exists(settingsPath)) File.Copy(settingsPath, BackupPath(settingsPath), overwrite: true);
        var tmp = settingsPath + ".tmp";
        File.WriteAllText(tmp, "{}");
        File.Move(tmp, settingsPath, overwrite: true);
    }

    /// <summary>Dove <see cref="ResetFile"/> salva il file sostituito.</summary>
    public static string BackupPath(string settingsPath) => settingsPath + ".bak";

    /// <summary>
    /// Riscrive le chiavi Models e Device lasciando intatte tutte le altre (PythonPath,
    /// EngineArgs, ...), in modo atomico (.tmp + replace). Models tiene solo i preset diversi dal
    /// predefinito, Device "auto" toglie la chiave. pythonPath null = non toccarlo. Un file
    /// illeggibile viene sovrascritto: la pagina mostra i predefiniti e salvare lo ripara.
    /// </summary>
    public static void Save(string settingsPath, Catalog catalog, IReadOnlyDictionary<string, string> models, string device,
        string? pythonPath = null, string? menuIcons = null, bool? forceGpu = null, bool? checkUpdates = null)
    {
        foreach (var (preset, model) in models)
        {
            if (!ModelCatalog.DefaultModels.ContainsKey(preset))
                throw new ArgumentException($"qualità sconosciuta in «Models»: {preset}", nameof(models));
            if (!catalog.IsChoice(model))
                throw new ArgumentException($"modello non disponibile per la qualità {ModelCatalog.QualityName(preset)}: {model}", nameof(models));
        }
        if (device is not ("auto" or "cpu"))
            throw new ArgumentException($"il valore di «Device» deve essere auto o cpu (trovato: {device})", nameof(device));
        if (menuIcons is not null && !IsMenuIconsValue(menuIcons))
            throw new ArgumentException($"il valore di «MenuIcons» deve essere auto, light o dark (trovato: {menuIcons})", nameof(menuIcons));

        var root = Sanitize(settingsPath, catalog);
        root.Remove("Models");
        root.Remove("Device");
        var changed = ModelCatalog.Presets
            .Where(p => models.TryGetValue(p.Key, out var m) && m != ModelCatalog.DefaultModels[p.Key])
            .ToList();
        if (changed.Count > 0)
        {
            var obj = new JsonObject();
            foreach (var p in changed) obj[p.Key] = models[p.Key];
            root["Models"] = obj;
        }
        if (device != "auto") root["Device"] = device;
        if (pythonPath is not null)
        {
            root["PythonPath"] = pythonPath;
        }
        // menuIcons null = non toccarlo; "auto" toglie la chiave come Device.
        if (menuIcons is not null)
        {
            root.Remove("MenuIcons");
            if (menuIcons != "auto") root["MenuIcons"] = menuIcons;
        }

        // null = non toccarli; il valore predefinito toglie la chiave.
        if (forceGpu is { } force)
        {
            root.Remove("ForzaGpu");
            if (force) root["ForzaGpu"] = true;
        }
        if (checkUpdates is { } check)
        {
            root.Remove("ControllaVersioni");
            if (!check) root["ControllaVersioni"] = false;
        }

        // Installata, il file sta in %LOCALAPPDATA%\BackDropped: la cartella puo' non esserci ancora.
        if (Path.GetDirectoryName(Path.GetFullPath(settingsPath)) is { } dir) Directory.CreateDirectory(dir);
        var tmp = settingsPath + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, settingsPath, overwrite: true);
    }

    private static readonly string[] StringKeys = ["PythonPath", "LogDirectory", "WorkingDirectory"];
    private static readonly string[] KnownKeys =
        ["PythonPath", "EngineArgs", "LogDirectory", "WorkingDirectory", "Models", "Device", "MenuIcons", "CatalogUrl",
            "ForzaGpu", "ControllaVersioni"];

    /// <summary>
    /// Il contenuto valido del file, con i nomi canonici: chiavi sconosciute, tipi sbagliati, modelli
    /// o dispositivi non ammessi e doppioni si scartano; un file illeggibile o con radice non oggetto
    /// vale come vuoto. Gli errori di lettura del disco (IOException) passano.
    /// </summary>
    private static JsonObject Sanitize(string settingsPath, Catalog catalog) => Sanitize(settingsPath, catalog, out _);

    private static JsonObject Sanitize(string settingsPath, Catalog catalog, out Dictionary<string, string> retired)
    {
        var clean = new JsonObject();
        retired = [];
        List<KeyValuePair<string, JsonNode?>>? root = null;
        try
        {
            // L'elenco si materializza qui: JsonObject e' pigro e un doppione di chiave
            // lancia solo quando lo si scorre.
            if (File.Exists(settingsPath) && JsonNode.Parse(File.ReadAllText(settingsPath)) is JsonObject obj0)
                root = obj0.ToList();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
        }
        if (root is null) return clean;

        foreach (var (key, value) in root)
        {
            var name = KnownKeys
                .FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (name is null || clean.ContainsKey(name)) continue;

            if (StringKeys.Contains(name))
            {
                if (value is JsonValue v && v.TryGetValue<string>(out var str)) clean[name] = str;
            }
            else if (name == "EngineArgs")
            {
                if (value is JsonArray arr
                    && arr.All(e => e is JsonValue ev && ev.TryGetValue<string>(out _)))
                {
                    var copy = new JsonArray();
                    foreach (var e in arr) copy.Add(e!.GetValue<string>());
                    clean[name] = copy;
                }
            }
            else if (name == "Models")
            {
                if (value is not JsonObject obj) continue;
                // Anche qui JsonObject e' pigro: un doppione dentro Models lancia allo scorrimento,
                // e allora tutto Models vale come assente (i predefiniti).
                List<KeyValuePair<string, JsonNode?>> entries;
                try { entries = obj.ToList(); }
                catch (ArgumentException) { continue; }
                var good = new JsonObject();
                foreach (var (preset, model) in entries)
                {
                    if (!ModelCatalog.DefaultModels.ContainsKey(preset)
                        || model is not JsonValue mv || !mv.TryGetValue<string>(out var m))
                        continue;
                    if (catalog.IsChoice(m)) good[preset] = m;
                    else if (Catalog.IsWellFormedKey(m)) retired[preset] = m;
                }
                if (good.Count > 0) clean[name] = good;
            }
            else if (name == "MenuIcons")
            {
                if (value is JsonValue iv && iv.TryGetValue<string>(out var icons) && IsMenuIconsValue(icons))
                    clean[name] = icons;
            }
            else if (name == "CatalogUrl")
            {
                if (value is JsonValue uv && uv.TryGetValue<string>(out var url) && IsCatalogUrlValue(url))
                    clean[name] = url;
            }
            else if (name is "ForzaGpu" or "ControllaVersioni")
            {
                if (value is JsonValue bv && bv.TryGetValue<bool>(out var flag)) clean[name] = flag;
            }
            else if (value is JsonValue dv && dv.TryGetValue<string>(out var d) && d is "auto" or "cpu")
            {
                clean[name] = d;
            }
        }
        return clean;
    }

    /// <summary>
    /// Come <see cref="Load"/> ma senza mai lanciare per un file con errori: usa le sole chiavi valide
    /// e i predefiniti per il resto. Serve alla pagina Impostazioni, che con un file rotto deve
    /// comunque mostrare cio' che di buono c'e' (per esempio il Python).
    /// </summary>
    public static EngineSettings LoadLenient(string settingsPath, string defaultLogDirectory, Catalog catalog) =>
        LoadLenient(settingsPath, DevelopmentDefaults(settingsPath, defaultLogDirectory), catalog);

    public static EngineSettings LoadLenient(string settingsPath, EngineSettings defaults, Catalog catalog)
    {
        JsonObject clean;
        Dictionary<string, string> retired;
        try { clean = Sanitize(settingsPath, catalog, out retired); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return defaults; }

        return new EngineSettings(
            (string?)clean["PythonPath"] ?? defaults.PythonPath,
            clean["EngineArgs"] is JsonArray a ? a.Select(e => e!.GetValue<string>()).ToArray() : defaults.EngineArgs,
            (string?)clean["LogDirectory"] ?? defaults.LogDirectory,
            (string?)clean["WorkingDirectory"] ?? defaults.WorkingDirectory)
        {
            Models = clean["Models"] is JsonObject m
                ? m.ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>())
                : new Dictionary<string, string>(),
            RetiredModels = retired,
            Device = (string?)clean["Device"] ?? "auto",
            MenuIcons = (string?)clean["MenuIcons"] ?? "auto",
            CatalogUrl = (string?)clean["CatalogUrl"] ?? DefaultCatalogUrl,
            ForceGpu = (bool?)clean["ForzaGpu"] ?? false,
            CheckUpdates = (bool?)clean["ControllaVersioni"] ?? true,
            NumbaCacheDirectory = defaults.NumbaCacheDirectory,
        };
    }
}
