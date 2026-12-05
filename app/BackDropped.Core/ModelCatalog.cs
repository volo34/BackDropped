using static BackDropped.Core.Lang;

namespace BackDropped.Core;

/// <summary>
/// Predefiniti e nomi dei preset (spec Fase 2d). I modelli non stanno piu' qui: li elenca il catalogo
/// letto da file (<c>Catalog</c>, Fase 2e), che il Core legge e l'estensione del menu no.
/// </summary>
public static class ModelCatalog
{
    /// <summary>Come removebg/presets.py: un test legge quel file e confronta.</summary>
    public static readonly IReadOnlyDictionary<string, string> DefaultModels = new Dictionary<string, string>
    {
        ["veloce"] = "birefnet_lite",
        ["normale"] = "birefnet_matting",
        ["massima"] = "birefnet_hr_matting",
    };

    /// <summary>I preset nell'ordine della pagina e le etichette del menu, nella lingua della sessione.</summary>
    public static IReadOnlyList<(string Key, string Label)> Presets =>
        [("veloce", T("Qualità bassa", "Low quality")), ("normale", T("Qualità media", "Medium quality")), ("massima", T("Qualità alta", "High quality"))];

    /// <summary>Il nome della qualita' mostrato all'utente: Bassa, Media, Alta (chiavi interne invariate).</summary>
    public static string QualityName(string preset) => preset switch
    {
        "veloce" => T("Bassa", "Low"),
        "normale" => T("Media", "Medium"),
        "massima" => T("Alta", "High"),
        _ => preset,
    };
}
