using System.ComponentModel;

namespace BackDropped.Core;

public enum BatchState { Queued, Loading, Running, Finished }

/// <summary>Un preset e i file di una selezione di Esplora risorse: il motore li esegue insieme.</summary>
public sealed class Batch : INotifyPropertyChanged
{
    private readonly List<FileJob> _jobs = [];
    private BatchState _state;
    private string? _device;
    private string? _logPath;
    private string? _errorMessage;

    public Batch(int id, string preset)
    {
        Id = id;
        Preset = preset;
    }

    public int Id { get; }
    public string Preset { get; }
    public IReadOnlyList<FileJob> Jobs => _jobs;

    public BatchState State { get => _state; internal set => Set(ref _state, value, nameof(State)); }
    public string? Device { get => _device; internal set => Set(ref _device, value, nameof(Device)); }
    public string? LogPath { get => _logPath; set => Set(ref _logPath, value, nameof(LogPath)); }
    public string? ErrorMessage { get => _errorMessage; internal set => Set(ref _errorMessage, value, nameof(ErrorMessage)); }

    internal void AddJob(FileJob job) => _jobs.Add(job);
    internal bool RemoveJob(FileJob job)
    {
        Forget(job);
        return _jobs.Remove(job);
    }

    internal void RemoveJobs(IReadOnlySet<FileJob> jobs)
    {
        foreach (var job in jobs) if (job.Batch == this) Forget(job);
        _jobs.RemoveAll(jobs.Contains);
    }

    // I job del lotto per indice del motore, riempito da BatchQueue.Start: niente scansione a ogni evento.
    private FileJob?[] _byIndex = [];

    internal void SetIndexes(FileJob[] byIndex) => _byIndex = byIndex;

    // Indici non trovati (job superati e tolti dal lotto): null, e l'evento si ignora.
    internal FileJob? JobAt(int index) => index >= 0 && index < _byIndex.Length ? _byIndex[index] : null;

    private void Forget(FileJob job)
    {
        if (job.Index >= 0 && job.Index < _byIndex.Length && _byIndex[job.Index] == job) _byIndex[job.Index] = null;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
