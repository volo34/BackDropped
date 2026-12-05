using Microsoft.UI.Xaml;
using BackDropped.Core;
using static BackDropped.Core.Lang;

namespace BackDropped;

/// <summary>
/// Testi e visibilita' di una riga della lista, come funzioni pure usate da x:Bind. Con
/// Mode=OneWay x:Bind ricalcola la funzione quando cambia uno qualunque dei suoi argomenti
/// (FileJob notifica ogni proprieta'), quindi non serve un modello di vista per riga da tenere
/// allineato con BatchQueue.Jobs.
/// </summary>
public static class FileJobView
{
    public static string OutputName(string outputPath) => Path.GetFileName(outputPath);

    public static string PresetName(string preset) => ModelCatalog.QualityName(preset);

    // "da gatto.jpg · Alta · circa 40 s rimanenti": il tempo rimanente solo quando il motore da'
    // eta_s (spec §5, barra); a lavoro finito il tempo impiegato.
    public static string Details(string inputPath, string preset, JobStatus status, double? etaSeconds, TimeSpan? elapsed)
    {
        var text = T($"da {Path.GetFileName(inputPath)} · {PresetName(preset)}", $"from {Path.GetFileName(inputPath)} · {PresetName(preset)}");
        if (status == JobStatus.Done && elapsed is { } e)
            return T($"{text} · pronta in {Duration(e.TotalSeconds)}", $"{text} · ready in {Duration(e.TotalSeconds)}");
        if (status == JobStatus.Running && etaSeconds is { } eta)
            return T($"{text} · circa {Duration(eta)} rimanenti", $"{text} · about {Duration(eta)} left");
        return text;
    }

    public static string StateLabel(JobStatus status, string? stage) => status switch
    {
        JobStatus.Waiting => T("In attesa", "Waiting"),
        // Fra file_start e il primo progress lo stadio non e' ancora arrivato: il motore ha
        // appena aperto il file, e il primo stadio e' proprio la lettura.
        JobStatus.Running => StageProgress.Label(stage ?? "load"),
        JobStatus.Cancelling => T("Annullamento…", "Canceling…"),
        JobStatus.Cancelled => T("Annullata", "Canceled"),
        // Fatto ed errore li dice l'icona; il messaggio d'errore ha la sua riga.
        _ => "",
    };

    public static Visibility ProgressVisibility(JobStatus status) =>
        Show(status is JobStatus.Running or JobStatus.Cancelling);

    // Il pulsante resta al suo posto anche in Annullamento… (disattivato), cosi' la riga non
    // salta; a lavoro finito lascia il posto all'icona ✔ o ✖.
    public static Visibility SkipVisibility(JobStatus status) =>
        Show(status is JobStatus.Waiting or JobStatus.Running or JobStatus.Cancelling);

    public static bool CanSkip(JobStatus status) => status is JobStatus.Waiting or JobStatus.Running;

    public static Visibility DoneVisibility(JobStatus status) => Show(status == JobStatus.Done);

    public static Visibility ErrorVisibility(JobStatus status) => Show(status == JobStatus.Error);

    public static Visibility MessageVisibility(string? message) => Show(!string.IsNullOrEmpty(message));

    public static string SkipName(string outputPath) => T($"Annulla {OutputName(outputPath)}", $"Cancel {OutputName(outputPath)}");

    /// <summary>"40 s", "1 min 20 s": per il tempo impiegato ("pronta in …") e per quello rimanente della riga.</summary>
    public static string Duration(double seconds)
    {
        // Mai "0 s": sotto il secondo si arrotonda a 1, che si legge bene anche dopo "circa".
        var total = Math.Max(1, (int)Math.Round(seconds));
        if (total < 60) return $"{total} s";
        var s = total % 60;
        return s == 0
            ? $"{total / 60} min"
            : $"{total / 60} min {s} s";
    }

    /// <summary>Per la testata, dove basta l'ordine di grandezza: "circa 40 s", "circa 2 min" (poi " rimanenti").</summary>
    public static string RoughDuration(TimeSpan remaining)
    {
        var seconds = remaining.TotalSeconds;
        if (seconds < 60) return T($"circa {Math.Max(1, (int)Math.Ceiling(seconds))} s", $"about {Math.Max(1, (int)Math.Ceiling(seconds))} s");
        return T($"circa {(int)Math.Ceiling(seconds / 60)} min", $"about {(int)Math.Ceiling(seconds / 60)} min");
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
