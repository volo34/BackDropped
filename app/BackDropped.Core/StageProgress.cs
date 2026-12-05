using static BackDropped.Core.Lang;

namespace BackDropped.Core;

/// <summary>
/// Avanzamento complessivo di un file a partire dallo stadio corrente: gli stadi non
/// durano uguale (su CPU l'inferenza e' quasi tutto), quindi una barra a pesi uguali
/// salterebbe a 20% e poi starebbe ferma.
/// </summary>
public static class StageProgress
{
    private static readonly string[] StageNames = ["load", "inference", "refine", "foreground", "save"];

    public static IReadOnlyList<string> Stages { get; } = Array.AsReadOnly(StageNames);

    // Secondi medi per stadio, nell'ordine di Stages, misurati con bakeoff/results/
    // batch_timing_veloce_n10.json e batch_timing_normale_n3_onnx.json (CPU, backend onnx) e
    // bakeoff/incoming/PC_C/batch_timing_{veloce,normale,massima}_n10.json (CUDA).
    // Le misure sono precedenti all'accelerazione del salvataggio PNG: `save` vale ora circa
    // 0,2 volte il registrato, quindi e' gia' scalato qui (4,311 -> 0,862, ecc.).
    // Su CPU non esiste una misura di `massima`: e' `normale` CPU con il raffinamento (cf) di
    // `massima` CUDA (4,348 s), perche' cf gira su CPU su ogni macchina e i suoi secondi valgono ovunque.
    // I pesi sono questi secondi divisi per il totale della riga, cosi' ogni tabella somma a 1.
    private static readonly Dictionary<(string Device, string Preset), double[]> Seconds = new()
    {
        [("cpu", "veloce")] = [0.287, 16.63, 0.518, 2.185, 0.862],
        [("cpu", "normale")] = [0.261, 53.408, 1.22, 2.268, 0.156],
        [("cpu", "massima")] = [0.261, 53.408, 4.348, 2.268, 0.156],
        [("cuda", "veloce")] = [0.171, 0.334, 0.285, 0.921, 0.552],
        [("cuda", "normale")] = [0.171, 1.191, 0.561, 0.947, 0.549],
        [("cuda", "massima")] = [0.170, 1.223, 4.348, 0.879, 0.552],
    };

    private static readonly Dictionary<(string Device, string Preset), double[]> Weights =
        Seconds.ToDictionary(kv => kv.Key, kv =>
        {
            var total = kv.Value.Sum();
            return kv.Value.Select(s => s / total).ToArray();
        });

    private static string? LabelOf(string stage) => stage switch
    {
        "load" => T("Apertura", "Opening"),
        "inference" => T("Rimozione sfondo", "Removing background"),
        "refine" => T("Rifinitura bordi", "Refining edges"),
        "foreground" => T("Correzione colori", "Correcting colors"),
        "save" => T("Salvataggio", "Saving"),
        _ => null,
    };

    // Device o preset sconosciuti: si ripiega su cpu/normale invece di non mostrare nulla.
    private static (string Device, string Preset) Key(string device, string preset) =>
        (device == "cuda" ? "cuda" : "cpu", preset is "veloce" or "massima" ? preset : "normale");

    /// <summary>
    /// Secondi misurati per lo stadio (le stesse tabelle dei pesi, stessi ripieghi di
    /// <see cref="Overall"/>); 0 per uno stadio sconosciuto, di cui non si sa quanto dura.
    /// </summary>
    public static double ExpectedSeconds(string device, string preset, string stage)
    {
        var i = Array.IndexOf(StageNames, stage);
        return i < 0 ? 0 : Seconds[Key(device, preset)][i];
    }

    public static double Overall(string device, string preset, string stage, double fraction)
    {
        var w = Weights[Key(device, preset)];

        // Funzione senza memoria: di uno stadio sconosciuto non si sa quanto manca, quindi
        // restituisce 0 e sta al chiamante tenere l'ultimo valore noto (la barra non torna indietro).
        var i = Array.IndexOf(StageNames, stage);
        if (i < 0) return 0;

        var f = Math.Clamp(double.IsNaN(fraction) ? 0 : fraction, 0, 1);
        var before = 0.0;
        for (var k = 0; k < i; k++) before += w[k];
        return Math.Clamp(before + w[i] * f, 0, 1);
    }

    public static string Label(string stage) => LabelOf(stage) ?? stage;
}
