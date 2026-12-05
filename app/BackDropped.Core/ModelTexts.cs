using static BackDropped.Core.Lang;

namespace BackDropped.Core;

/// <summary>I testi della sezione «Modelli» delle Impostazioni (Fase 2e), nel tono di proposta-testi.</summary>
public static class ModelTexts
{
    /// <summary>MB decimali come Esplora file mostra i download: «445 MB», «1,1 GB» («1.1 GB» in inglese).</summary>
    public static string Size(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        var mb = bytes / 1_000_000.0;
        if (mb < 1) return T("meno di 1 MB", "less than 1 MB");
        if (mb < 999.5) return $"{Math.Round(mb).ToString("0", Culture)} MB";
        var gb = mb / 1000;
        return $"{gb.ToString(gb < 10 ? "0.#" : "0", Culture)} GB";
    }

    public static string Status(ModelState state, bool checking) => state.Status switch
    {
        ModelStatus.Installed => T($"Scaricato · {Size(state.SizeBytes)}", $"Downloaded · {Size(state.SizeBytes)}"),
        ModelStatus.NotInstalled => T("Non scaricato", "Not downloaded"),
        ModelStatus.Queued => T("In attesa…", "Waiting…"),
        ModelStatus.Downloading when state.TotalBytes is > 0 and var total => T($"{Size(state.DoneBytes)} di {Size(total)}", $"{Size(state.DoneBytes)} of {Size(total)}"),
        ModelStatus.Downloading => T("Download in corso…", "Downloading…"),
        ModelStatus.Cancelling => T("Annullamento…", "Canceling…"),
        ModelStatus.Removing => T("Rimozione…", "Removing…"),
        ModelStatus.Unsupported => T("Non supportato", "Not supported"),
        _ => checking ? T("Verifica…", "Checking…") : "",
    };

    /// <summary>
    /// La seconda riga della scheda: dimensione (solo se non scaricato: da scaricato la dice lo stato,
    /// con il valore vero), licenza e, se serve, perche' non si puo' rimuovere.
    /// </summary>
    public static string Facts(CatalogModel model, IReadOnlyList<string> usedBy, bool installed = false)
    {
        var parts = new List<string>();
        if (!installed) parts.Add(T($"Circa {Size((long)(model.SizeMb * 1_000_000))}", $"About {Size((long)(model.SizeMb * 1_000_000))}"));
        if (model.License.Length > 0) parts.Add(T($"Licenza {model.License}", $"License {model.License}"));
        var text = string.Join(" · ", parts);
        if (usedBy.Count > 0)
            text += T($" · In uso per {JoinAnd(usedBy)}.", $" · In use for {JoinAnd(usedBy)}.");
        return text;
    }

    public static string CatalogUpdated(DateOnly date) => date == DateOnly.MinValue
        ? T("Catalogo mancante. Reinstalla l'app.", "Catalog missing. Reinstall the app.")
        : T($"Catalogo aggiornato il {date.ToString("d MMMM yyyy", Culture)}", $"Catalog updated {date.ToString("MMMM d, yyyy", Culture)}");

    /// <summary>
    /// Il modello scelto per alcune qualita' non e' piu' nel catalogo (review I3): avviso informativo,
    /// le foto si elaborano con il predefinito. Una frase per qualita', nell'ordine Bassa/Media/Alta:
    /// «Qualità Bassa: fallback su BiRefNet Lite.» (il titolo della barra dice gia' «Modello non più disponibile»).
    /// </summary>
    public static string Retired(IReadOnlyDictionary<string, string> retired, Catalog catalog) => string.Join(" ",
        ModelCatalog.Presets.Where(p => retired.ContainsKey(p.Key)).Select(p => T(
            $"Qualità {ModelCatalog.QualityName(p.Key)}: fallback su {DefaultName(p.Key, catalog)}.",
            $"{ModelCatalog.QualityName(p.Key)} quality: using {DefaultName(p.Key, catalog)} instead.")));

    /// <summary>Il nome del modello predefinito di una qualita' (il codice se il catalogo non lo conosce).</summary>
    public static string DefaultName(string preset, Catalog catalog)
    {
        var key = ModelCatalog.DefaultModels[preset];
        return catalog.Find(key)?.Name ?? key;
    }

    /// <summary>
    /// Le qualita' di cui il modello e' il predefinito (ModelCatalog.DefaultModels), nell'ordine Bassa/Media/Alta:
    /// «(predefinito per Alta)». Vuoto se non lo e' di nessuna.
    /// </summary>
    public static string DefaultNote(string key)
    {
        var qualities = ModelCatalog.Presets
            .Where(p => ModelCatalog.DefaultModels.GetValueOrDefault(p.Key) == key)
            .Select(p => ModelCatalog.QualityName(p.Key))
            .ToList();
        return qualities.Count == 0 ? "" : T($"(predefinito per {JoinAnd(qualities)})", $"(default for {JoinAnd(qualities)})");
    }

    /// <summary>Il riassunto nell'intestazione dell'elenco dei modelli: «3 scaricati su 10».</summary>
    public static string InstalledCount(int installed, int total) => T(
        $"{installed} {(installed == 1 ? "scaricato" : "scaricati")} su {total}",
        $"{installed} of {total} downloaded");

    private static string JoinAnd(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} {T("e", "and")} {items[^1]}";
}
