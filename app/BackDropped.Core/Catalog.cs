using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BackDropped.Core;

/// <summary>Il catalogo non si legge: radice rotta, schema non supportato. Il messaggio va nel log.</summary>
public sealed class CatalogException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Una voce del catalogo dei modelli (spec Fase 2e §1).</summary>
public sealed record CatalogModel(
    string Key, string Name, string Description, string Loader, string Repo, string Revision,
    int? Resolution, double SizeMb, string License, double? CpuSeconds, double? GpuSeconds, bool InSelector,
    bool Recommended = false, string? DescriptionEn = null)
{
    /// <summary>
    /// La riga sotto Bassa/Media/Alta e nelle schede dei modelli: la descrizione del catalogo nella
    /// lingua dell'app (<see cref="Lang.Code"/>), gia' il testo approvato per intero (cosa fa, poi i
    /// tempi per foto); i «tempi» numerici restano dati per chi li vuole.
    /// </summary>
    public string Detail => DescriptionFor(Lang.Code);

    /// <summary>
    /// La descrizione nella lingua dell'app (codice ISO a due lettere, es. «it», «en»): l'italiano
    /// per «it», altrimenti l'inglese («descrizione_en», dal catalogo numero 7), e l'italiano se la
    /// voce non ha l'inglese. La lingua la sceglie chi chiama.
    /// </summary>
    public string DescriptionFor(string? twoLetterLanguage) =>
        string.Equals(twoLetterLanguage, "it", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(DescriptionEn)
            ? Description
            : DescriptionEn;

    public ModelChoice ToChoice() => new(Key, Name, Detail, Recommended);
}

/// <summary>
/// Il catalogo dei modelli letto da file: unica fonte per motore e app. Le voci non valide si
/// scartano una a una (come fa il motore); una radice illeggibile o uno schema sconosciuto fanno
/// rifiutare tutto il file. Il caricatore non si controlla qui: lo sa solo il motore (comando
/// «modelli»), e una voce che il motore non riporta e' «non supportata da questa versione».
/// </summary>
public sealed partial class Catalog
{
    public const int SupportedSchema = 1;

    // La chiave diventa un argomento del motore e il nome di una cartella: solo minuscole, cifre e _.
    [GeneratedRegex("^[a-z0-9][a-z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
    // La revisione e' un commit fissato (trust_remote_code esegue il codice di quella versione), mai un ramo.
    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex RevisionPattern();
    // "proprietario/nome" di HuggingFace, senza URL ne' percorsi.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex RepoPattern();

    private Catalog(int schemaVersion, int number, DateOnly updated, IReadOnlyList<CatalogModel> models)
    {
        SchemaVersion = schemaVersion;
        Number = number;
        Updated = updated;
        Models = models;
    }

    /// <summary>Nessun catalogo leggibile: nessun modello.</summary>
    public static Catalog Empty { get; } = new(SupportedSchema, 0, DateOnly.MinValue, []);

    public int SchemaVersion { get; }

    /// <summary>
    /// «numero»: intero che cresce a ogni catalogo pubblicato (0 se assente). Si adotta solo un
    /// catalogo con un numero piu' grande di quello in uso: una copia vecchia, anche se firmata e con
    /// la stessa data, non torna mai indietro.
    /// </summary>
    public int Number { get; }

    public DateOnly Updated { get; }
    public IReadOnlyList<CatalogModel> Models { get; }

    /// <summary>I modelli proposti nel selettore delle qualita', nell'ordine del file.</summary>
    public IReadOnlyList<ModelChoice> Choices => Models.Where(m => m.InSelector).Select(m => m.ToChoice()).ToList();

    public CatalogModel? Find(string key) => Models.FirstOrDefault(m => m.Key == key);

    /// <summary>Un nome di modello possibile (minuscole, cifre e _), che sia o no nel catalogo.</summary>
    public static bool IsWellFormedKey(string? key) => key is not null && KeyPattern().IsMatch(key);

    /// <summary>Ammesso come modello di una qualita' in removebg.settings.json.</summary>
    public bool IsChoice(string key) => Find(key) is { InSelector: true };

    /// <summary>I modelli predefiniti dei preset (presets.py) che questo catalogo non propone.</summary>
    public IReadOnlyList<string> MissingDefaults() =>
        ModelCatalog.DefaultModels.Values.Distinct().Where(k => !IsChoice(k)).ToList();

    public static Catalog Parse(string json)
    {
        try
        {
            // Un BOM davanti (editor di Windows) non rende illeggibile il file.
            using var doc = JsonDocument.Parse(json.TrimStart('﻿'));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new CatalogException("il catalogo non è un oggetto JSON");
            if (!root.TryGetProperty("versione_schema", out var schemaEl) || schemaEl.ValueKind != JsonValueKind.Number
                || !schemaEl.TryGetInt32(out var schema))
                throw new CatalogException("manca «versione_schema»");
            if (schema != SupportedSchema)
                throw new CatalogException($"versione dello schema non supportata: {schema}");
            var number = 0;
            if (root.TryGetProperty("numero", out var numEl)
                && (numEl.ValueKind != JsonValueKind.Number || !numEl.TryGetInt32(out number) || number < 0))
                throw new CatalogException("«numero» non è un intero positivo");
            if (!root.TryGetProperty("aggiornato", out var updEl) || updEl.ValueKind != JsonValueKind.String
                || !DateOnly.TryParseExact(updEl.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var updated))
                throw new CatalogException("«aggiornato» manca o non è una data AAAA-MM-GG");
            if (!root.TryGetProperty("modelli", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new CatalogException("manca l'elenco «modelli»");

            var models = new List<CatalogModel>();
            foreach (var e in list.EnumerateArray())
            {
                if (ReadEntry(e) is { } m && models.All(x => x.Key != m.Key))
                    models.Add(m);
            }
            return new Catalog(schema, number, updated, models);
        }
        // InvalidOperationException: GetString su una stringa con un surrogato spaiato («\uD800»).
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new CatalogException($"il catalogo non è JSON valido: {ex.Message}", ex);
        }
    }

    public static Catalog Load(string path) => Parse(File.ReadAllText(path));

    private static CatalogModel? ReadEntry(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var key = Str(e, "chiave");
        var name = Str(e, "nome");
        var loader = Str(e, "caricatore");
        var repo = Str(e, "repo");
        var revision = Str(e, "revisione");
        if (key is null || !KeyPattern().IsMatch(key)) return null;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(loader)) return null;
        if (repo is null || !RepoPattern().IsMatch(repo) || repo.Contains("..")) return null;
        if (revision is null || !RevisionPattern().IsMatch(revision)) return null;

        double? cpu = null, gpu = null;
        if (e.TryGetProperty("tempi", out var t) && t.ValueKind == JsonValueKind.Object)
        {
            cpu = Num(t, "cpu_s");
            gpu = Num(t, "gpu_s");
        }
        var resolution = Num(e, "risoluzione");
        return new CatalogModel(key, name.Trim(), Str(e, "descrizione")?.Trim() ?? "", loader, repo, revision,
            resolution is >= int.MinValue and <= int.MaxValue ? (int)resolution.Value : null,
            Math.Max(0, Num(e, "dimensione_mb") ?? 0),
            Str(e, "licenza") ?? "",
            cpu is >= 0 ? cpu : null, gpu is >= 0 ? gpu : null,
            e.TryGetProperty("nel_selettore", out var sel) && sel.ValueKind == JsonValueKind.True,
            // «consigliato»: badge nella scheda e nel menu delle qualita' (catalogo numero 5).
            e.TryGetProperty("consigliato", out var rec) && rec.ValueKind == JsonValueKind.True,
            // «descrizione_en»: la descrizione in inglese (catalogo numero 7), facoltativa.
            Str(e, "descrizione_en")?.Trim() is { Length: > 0 } en ? en : null);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
}
