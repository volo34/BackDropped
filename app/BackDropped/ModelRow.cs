using System.ComponentModel;
using Microsoft.UI.Xaml;
using BackDropped.Core;
using static BackDropped.Core.Lang;

namespace BackDropped;

/// <summary>Una scheda della sezione «Modelli»: i dati del catalogo e lo stato che arriva dal motore.</summary>
public sealed class ModelRow(CatalogModel model) : INotifyPropertyChanged
{
    public CatalogModel Model { get; } = model;
    public string Key => Model.Key;
    public string Name => Model.Name;
    public bool Recommended => Model.Recommended;
    // «(predefinito per Alta)» accanto al nome, come nel menu delle qualita'.
    public string DefaultNote => ModelTexts.DefaultNote(Key);
    public bool IsDefault => DefaultNote.Length > 0;
    // Il nome letto dal lettore di schermo: come le voci del menu delle qualita' (ModelChoice.ToString).
    public string AccessibleName => Model.ToChoice().ToString();

    public string Description { get; private set; } = "";
    public string StatusText { get; private set; } = "";
    public string ActionText { get; private set; } = "";
    public string ActionName { get; private set; } = "";
    public bool ActionEnabled { get; private set; }
    public Visibility ActionVisibility { get; private set; } = Visibility.Collapsed;
    public Visibility ProgressVisibility { get; private set; } = Visibility.Collapsed;
    public bool IsIndeterminate { get; private set; }
    public double Progress { get; private set; }

    /// <summary>Cosa fa il pulsante adesso.</summary>
    public ModelAction Action { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(ModelState state, bool checking, IReadOnlyList<string> usedBy)
    {
        var detail = Model.Detail.Length > 0 ? Model.Detail + "\n" : "";
        Description = detail + (state.Status == ModelStatus.Installed
            ? ModelTexts.Facts(Model, usedBy, installed: true)
            : ModelTexts.Facts(Model, []));
        StatusText = ModelTexts.Status(state, checking);

        (Action, ActionText, ActionEnabled) = state.Status switch
        {
            ModelStatus.Installed => (ModelAction.Remove, UiTexts.Remove, usedBy.Count == 0),
            ModelStatus.NotInstalled => (ModelAction.Download, UiTexts.Download, true),
            ModelStatus.Queued or ModelStatus.Downloading => (ModelAction.Cancel, UiTexts.Cancel, true),
            ModelStatus.Cancelling => (ModelAction.Cancel, UiTexts.Cancel, false),
            ModelStatus.Removing => (ModelAction.Remove, UiTexts.Remove, false),
            _ => (ModelAction.None, "", false),
        };
        ActionVisibility = Action == ModelAction.None ? Visibility.Collapsed : Visibility.Visible;
        ActionName = Action switch
        {
            ModelAction.Remove => T($"Rimuovi {Name}", $"Remove {Name}"),
            ModelAction.Download => T($"Scarica {Name}", $"Download {Name}"),
            ModelAction.Cancel => T($"Annulla il download di {Name}", $"Cancel the download of {Name}"),
            _ => "",
        };

        var downloading = state.Status is ModelStatus.Queued or ModelStatus.Downloading or ModelStatus.Cancelling;
        ProgressVisibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        IsIndeterminate = state.Status != ModelStatus.Downloading || state.TotalBytes is not > 0;
        Progress = state.TotalBytes is > 0 and var total ? 100.0 * state.DoneBytes / total : 0;

        // Stringa vuota: tutte le proprieta' sono cambiate.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

public enum ModelAction { None, Download, Cancel, Remove }
