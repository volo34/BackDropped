using System.ComponentModel;

namespace BackDropped.Core;

public enum JobStatus { Waiting, Running, Cancelling, Done, Error, Cancelled }

/// <summary>
/// Un file in coda. Nessun thread qui: chi usa la classe porta le chiamate sul thread della UI.
/// Le notifiche partono solo se il valore cambia davvero, per non ridisegnare la lista a vuoto.
/// </summary>
public sealed class FileJob : INotifyPropertyChanged
{
    private int _index = -1;
    private JobStatus _status;
    private string? _stage;
    private double _progress;
    private double? _etaSeconds;
    private TimeSpan? _elapsed;
    private string? _errorMessage;

    public FileJob(string inputPath, string preset, Batch batch)
    {
        InputPath = inputPath;
        Preset = preset;
        Batch = batch;
        // Rispecchia pipeline.output_path del motore: stessa cartella, <stem>_cutout.png.
        OutputPath = Path.Combine(Path.GetDirectoryName(inputPath) ?? "",
            PythonStem(Path.GetFileName(inputPath)) + "_cutout.png");
    }

    /// <summary>
    /// Lo stem di pathlib (PurePath.stem, Python 3.12 e 3.13): tutto prima dell'ultimo punto, ma solo se quel
    /// punto non e' il primo ne' l'ultimo carattere; altrimenti il nome intero. «.png» resta «.png» (C#
    /// GetFileNameWithoutExtension darebbe «»), «..png» da' «.», «a.» resta «a.», «.a.b» da' «.a».
    /// </summary>
    public static string PythonStem(string name)
    {
        var i = name.LastIndexOf('.');
        return i > 0 && i < name.Length - 1 ? name[..i] : name;
    }

    public string InputPath { get; }
    public string OutputPath { get; }
    public string Preset { get; }
    public Batch Batch { get; }

    // -1 finche' il lotto non parte: gli indici sono quelli che il motore conosce.
    public int Index { get => _index; internal set => Set(ref _index, value, nameof(Index)); }

    // Pubblico: annullare lavoro in coda vuol dire impostare Cancelled su un job Waiting.
    public JobStatus Status { get => _status; set => Set(ref _status, value, nameof(Status)); }
    public string? Stage { get => _stage; internal set => Set(ref _stage, value, nameof(Stage)); }
    public double Progress { get => _progress; internal set => Set(ref _progress, value, nameof(Progress)); }
    public double? EtaSeconds { get => _etaSeconds; internal set => Set(ref _etaSeconds, value, nameof(EtaSeconds)); }
    public TimeSpan? Elapsed { get => _elapsed; internal set => Set(ref _elapsed, value, nameof(Elapsed)); }
    public string? ErrorMessage { get => _errorMessage; internal set => Set(ref _errorMessage, value, nameof(ErrorMessage)); }

    // Per la barra a tempo (BatchQueue.Tick): quando e' iniziato lo stadio corrente e l'ultima
    // frazione vera data dal motore per quello stadio. Non sono da mostrare, quindi niente notifiche.
    internal DateTime StageStartedAt { get; set; }
    internal double StageFraction { get; set; }

    // Riga scartata all'accodamento (stesso file d'uscita): punta al lotto per il numero, ma non e' in
    // Batch.Jobs. Il suo errore e' della riga, anche se poi il lotto fallisce tutto.
    internal bool OutsideBatch { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
