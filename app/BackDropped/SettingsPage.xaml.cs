using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using BackDropped.Core;
using Windows.Storage.Pickers;
using static BackDropped.Core.Lang;

namespace BackDropped;

/// <summary>
/// Pagina delle impostazioni (Fase 2d). Ogni modifica si salva subito in removebg.settings.json e
/// vale dalla prossima elaborazione: App rilegge il file all'avvio di ogni gruppo di foto.
/// Sezione «Modelli» (Fase 2e): una scheda per modello del catalogo, con scarica, annulla e
/// rimuovi; i comandi passano dal motore, in coda con le foto (mai due elaborazioni insieme).
/// </summary>
public sealed partial class SettingsPage : UserControl
{
    private string _path = "";
    private EngineSettings _defaults = null!;
    private Window? _owner;
    private Action? _saved;
    private EngineSettings _current = null!;
    private Catalog _catalog = Catalog.Empty;
    // Vero mentre la pagina riempie i controlli dai valori letti: quei cambi non sono dell'utente.
    private bool _loading;
    private ModelManager? _models;
    private Func<bool, Task<CatalogUpdateResult>>? _checkCatalog;
    private readonly List<ModelRow> _rows = [];
    private int _modelsUpdateQueued;
    private bool _checkingCatalog;
    private string? _catalogMessage;

    public SettingsPage()
    {
        InitializeComponent();
        // I testi dello XAML (x:Bind a UiTexts) subito, non al Loading: altrimenti coprirebbero quelli che la
        // pagina scrive prima di comparire (intestazione del catalogo, «Scarica» accanto ai selettori...).
        Bindings.Update();
    }

    // La riga di dettaglio del modello scelto sta nella scheda, non dentro la ComboBox; se quel
    // modello non e' scaricato la scheda lo dice (e mostra «Scarica» accanto al selettore).
    private void UpdateDescriptions()
    {
        foreach (var (combo, card) in PresetCards())
        {
            if (combo.SelectedItem is not ModelChoice m)
            {
                card.Description = "";
                continue;
            }
            var text = m.Detail;
            // Alta aggiunge la rifinitura: la differenza va in testa, prima della descrizione del modello.
            if ((string)combo.Tag == "massima") text = T("Con rifinitura alpha matting dei bordi. ", "With alpha matting edge refinement. ") + text;
            // Il modello scelto nel file non e' piu' nel catalogo: la scheda mostra il predefinito e lo dice.
            if (_current?.RetiredModels.ContainsKey((string)combo.Tag) == true)
                text = T($"Modello non più disponibile, fallback su {m.Name}. ", $"Model no longer available, using {m.Name} instead. ") + text;
            if (_models is { StatusKnown: true } && _models.StateOf(m.Key).Status is not ModelStatus.Installed)
                text += T(" Non scaricato: si scarica alla prima foto.", " Not downloaded: it downloads with the first photo.");
            card.Description = text;
        }
    }

    private IEnumerable<ComboBox> PresetCombos() => [VeloceCombo, NormaleCombo, MassimaCombo];

    private IEnumerable<(ComboBox Combo, CommunityToolkit.WinUI.Controls.SettingsCard Card)> PresetCards() =>
        [(VeloceCombo, VeloceCard), (NormaleCombo, NormaleCard), (MassimaCombo, MassimaCard)];

    private Button DownloadButtonFor(ComboBox combo) =>
        combo == VeloceCombo ? VeloceDownload : combo == NormaleCombo ? NormaleDownload : MassimaDownload;

    /// <summary>La gestione dei modelli e il controllo manuale del catalogo (forza = ignora il limite di uno al giorno).</summary>
    public void AttachModels(ModelManager models, Func<bool, Task<CatalogUpdateResult>> checkCatalog)
    {
        _models = models;
        _checkCatalog = checkCatalog;
        // Changed arriva anche da thread di lavoro: si porta sul thread della pagina, uno alla volta.
        models.Changed += (_, _) =>
        {
            if (Interlocked.Exchange(ref _modelsUpdateQueued, 1) == 0)
                DispatcherQueue.TryEnqueue(() =>
                {
                    Volatile.Write(ref _modelsUpdateQueued, 0);
                    UpdateModels();
                });
        };
    }
    /// <summary>onSaved: chiamato dopo ogni salvataggio riuscito (la finestra toglie l'errore delle impostazioni).</summary>
    public void Initialize(string settingsPath, EngineSettings defaults, Window owner, Action onSaved)
    {
        _path = settingsPath;
        _defaults = defaults;
        _owner = owner;
        _saved = onSaved;
    }

    /// <summary>Rilegge il file e riempie i controlli; con un file rotto mostra i predefiniti.</summary>
    public void Refresh()
    {
        // Con un file con errori (gia' nell'InfoBar della finestra) si mostrano le sole chiavi
        // valide e i predefiniti per il resto; un salvataggio riscrive il file valido.
        var selection = App.CurrentCatalog();
        _catalog = selection.Catalog;
        _current = EngineSettings.LoadLenient(_path, _defaults, _catalog);

        _loading = true;
        try
        {
            foreach (var combo in PresetCombos())
                combo.ItemsSource = null;
            BuildModelRows();
            UpdatePresetChoices();
            DeviceCombo.SelectedIndex = _current.Device == "cpu" ? 1 : 0;
            PythonBox.Text = _current.PythonPath;
            MenuIconsCombo.SelectedIndex = _current.MenuIcons switch { "light" => 1, "dark" => 2, _ => 0 };
            ForceGpuToggle.IsOn = _current.ForceGpu;
            UpdatesToggle.IsOn = _current.CheckUpdates;
            ShowShellState();
        }
        finally
        {
            _loading = false;
        }
        UpdateDescriptions();
        ShowCatalogCard(selection);
        UpdateModels();
        UpdateNvidia();
        ShowAbout();
        PageBar.IsOpen = false;
        // Lo stato dei modelli lo sa solo il motore: si chiede a ogni apertura (in coda dietro alle foto).
        if (_models is not null) _ = _models.RefreshAsync();
    }

    // ---- modelli ----

    private void BuildModelRows()
    {
        _rows.Clear();
        _rows.AddRange(_catalog.Models.Select(m => new ModelRow(m)));
        ModelsExpander.ItemsSource = _rows.Where(r => r.Model.InSelector).ToList();
        var others = _rows.Where(r => !r.Model.InSelector).ToList();
        OtherModels.ItemsSource = others;
        OtherModels.Visibility = others.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Le qualita' come sono scelte adesso nella pagina (anche prima del salvataggio).
    private EngineSettings ChosenSettings() => _current with { Models = ChosenModels() };

    private string ChosenKey(ComboBox combo) =>
        (combo.SelectedItem as ModelChoice)?.Key ?? _current.ModelFor((string)combo.Tag);

    /// <summary>Stato dei modelli, regole d'uso, menu delle qualita' e pulsanti «Scarica» accanto ai selettori.</summary>
    private void UpdateModels()
    {
        if (_models is null) return;
        var checking = _models.IsChecking;
        var settings = ChosenSettings();
        foreach (var row in _rows)
            row.Update(_models.StateOf(row.Key), checking, ModelRules.UsedBy(settings, row.Key));
        ModelsBar.IsOpen = !_models.StatusKnown && !checking && _models.ListError is not null;
        // Il riassunto nell'intestazione degli elenchi chiusi: quanti modelli sono gia' su disco.
        ModelsExpander.Description = InstalledSummary(r => r.Model.InSelector);
        OtherModels.Description = InstalledSummary(r => !r.Model.InSelector);

        _loading = true;
        try { UpdatePresetChoices(); }
        finally { _loading = false; }
        UpdateDescriptions();
    }

    private string InstalledSummary(Func<ModelRow, bool> filter)
    {
        if (_models is not { StatusKnown: true }) return "";
        var rows = _rows.Where(filter).ToList();
        return ModelTexts.InstalledCount(rows.Count(r => _models.IsInstalled(r.Key)), rows.Count);
    }

    // Solo i modelli scaricati (piu' quello scelto ora); va chiamato con _loading vero.
    private void UpdatePresetChoices()
    {
        foreach (var combo in PresetCombos())
        {
            var current = ChosenKey(combo);
            var choices = ModelRules.ChoicesFor(_catalog, k => _models?.IsInstalled(k) == true, _models?.StatusKnown == true, current,
                removing: k => _models?.StateOf(k).Status == ModelStatus.Removing);
            if (combo.ItemsSource is not IReadOnlyList<ModelChoice> old || !old.SequenceEqual(choices))
            {
                combo.ItemsSource = choices;
                combo.SelectedItem = choices.FirstOrDefault(c => c.Key == current);
            }

            var button = DownloadButtonFor(combo);
            var state = _models?.StateOf(current) ?? ModelState.Unknown;
            var show = _models?.StatusKnown == true
                && state.Status is ModelStatus.NotInstalled or ModelStatus.Queued or ModelStatus.Downloading or ModelStatus.Cancelling;
            button.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            button.IsEnabled = state.Status == ModelStatus.NotInstalled;
            button.Content = state.Status switch
            {
                ModelStatus.NotInstalled => UiTexts.Download,
                ModelStatus.Queued => T("In attesa…", "Waiting…"),
                ModelStatus.Cancelling => T("Annullamento…", "Canceling…"),
                _ => T("Download in corso…", "Downloading…"),
            };
        }
    }

    private async void OnModelActionClick(object sender, RoutedEventArgs e)
    {
        if (_models is null || (sender as FrameworkElement)?.Tag is not string key) return;
        var row = _rows.FirstOrDefault(r => r.Key == key);
        if (row is null) return;
        try
        {
            switch (row.Action)
            {
                case ModelAction.Download:
                    await DownloadAsync(row.Model);
                    break;
                case ModelAction.Cancel:
                    _models.Cancel(key);
                    break;
                case ModelAction.Remove:
                    // Il pulsante e' gia' disattivato per un modello in uso: qui per sicurezza.
                    if (ModelRules.UsedBy(ChosenSettings(), key).Count > 0) return;
                    if (!await ConfirmRemoveAsync(row)) return;
                    // Si ricontrolla quando parte davvero (puo' aspettare un lotto): il file salvato dice
                    // se nel frattempo il modello e' stato scelto per una qualita'.
                    if (await _models.RemoveAsync(key, () =>
                            ModelRules.UsedBy(EngineSettings.LoadLenient(_path, _defaults, _catalog), key).Count == 0) is { } error)
                        Fail(T($"{row.Name} non è stato rimosso", $"{row.Name} wasn't removed"), error);
                    break;
            }
        }
        catch (Exception ex)
        {
            // async void: un'eccezione qui chiuderebbe l'app.
            Program.Log($"Gestione dei modelli, {row.Action} {key}: {ex}");
            Fail(OperationFailed, DetailsInLog);
        }
    }

    private async void OnPresetDownloadClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string preset) return;
        var combo = PresetCombos().First(c => (string)c.Tag == preset);
        if (_catalog.Find(ChosenKey(combo)) is not { } model) return;
        try { await DownloadAsync(model); }
        catch (Exception ex)
        {
            Program.Log($"Gestione dei modelli, download di {model.Key}: {ex}");
            Fail(OperationFailed, DetailsInLog);
        }
    }

    // Rimuovere costa un nuovo download: si chiede prima, con la dimensione che si libera.
    private async Task<bool> ConfirmRemoveAsync(ModelRow row)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = T($"Rimuovere {row.Name}?", $"Remove {row.Name}?"),
            Content = T($"Libera {ModelTexts.Size(_models?.StateOf(row.Key).SizeBytes ?? 0)}. Potrai scaricarlo di nuovo.",
                $"Frees {ModelTexts.Size(_models?.StateOf(row.Key).SizeBytes ?? 0)}. You can download it again."),
            PrimaryButtonText = UiTexts.Remove,
            CloseButtonText = UiTexts.Cancel,
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task DownloadAsync(CatalogModel model)
    {
        if (_models is null) return;
        await _models.Download(model.Key);
        if (_models.ErrorOf(model.Key) is { } error)
            Fail(T($"{model.Name} non è stato scaricato", $"{model.Name} wasn't downloaded"), error);
    }

    // ---- catalogo ----

    private void ShowCatalogCard(CatalogSelection selection)
    {
        CatalogCard.Header = ModelTexts.CatalogUpdated(selection.Catalog.Updated);
        var enabled = _current.CatalogUrl.Length > 0;
        CheckCatalogButton.IsEnabled = enabled && !_checkingCatalog;
        CatalogProgress.IsActive = _checkingCatalog;
        CatalogProgress.Visibility = _checkingCatalog ? Visibility.Visible : Visibility.Collapsed;
        CatalogCard.Description = !enabled ? T("Controllo disattivato.", "Check turned off.")
            : _checkingCatalog ? T("Controllo in corso…", "Checking…")
            : _catalogMessage ?? T("Aggiornamento automatico, una volta al giorno.", "Updates automatically, once a day.");
    }

    private async void OnCheckCatalogClick(object sender, RoutedEventArgs e)
    {
        if (_checkCatalog is null) return;
        _checkingCatalog = true;
        ShowCatalogCard(App.CurrentCatalog());
        try
        {
            var result = await _checkCatalog(true);
            _catalogMessage = result.Outcome switch
            {
                CatalogUpdateOutcome.Adopted => T("Catalogo aggiornato.", "Catalog updated."),
                CatalogUpdateOutcome.UpToDate => T("Già aggiornato.", "Already up to date."),
                CatalogUpdateOutcome.Rejected => T("Catalogo scaricato non valido, ignorato. Dettagli nel log.", "Downloaded catalog not valid, ignored. See the log for details."),
                _ => T("Controllo non riuscito. Controlla la connessione a Internet.", "Check failed. Check your internet connection."),
            };
        }
        catch (Exception ex)
        {
            Program.Log($"Controllo del catalogo: {ex}");
            _catalogMessage = T("Controllo non riuscito. Dettagli nel log.", "Check failed. See the log for details.");
        }
        finally
        {
            _checkingCatalog = false;
        }
        // Un catalogo nuovo puo' portare modelli nuovi: la pagina si ricostruisce.
        Refresh();
    }

    // ---- supporto NVIDIA (Fase 5) ----

    private NvidiaManager? _nvidia;
    private Func<Task>? _checkUpdates;
    private int _nvidiaUpdateQueued;
    private long? _nvidiaSize;
    private bool _nvidiaSizePending;
    // La scheda si chiede a DXGI una volta sola, fuori dal thread della finestra.
    private static readonly Lazy<Task<NvidiaCard?>> Card = new(() => Task.Run(NvidiaDetection.Detect));

    public void AttachNvidia(NvidiaManager nvidia, Func<Task> checkUpdates)
    {
        _nvidia = nvidia;
        _checkUpdates = checkUpdates;
        // Changed arriva anche da thread di lavoro: si porta sul thread della pagina, uno alla volta.
        nvidia.Changed += (_, _) =>
        {
            if (Interlocked.Exchange(ref _nvidiaUpdateQueued, 1) == 0)
                DispatcherQueue.TryEnqueue(() =>
                {
                    Volatile.Write(ref _nvidiaUpdateQueued, 0);
                    UpdateNvidia();
                });
        };
        _ = Card.Value.ContinueWith(_ => DispatcherQueue.TryEnqueue(UpdateNvidia), TaskScheduler.Default);
    }

    private enum NvidiaAction { None, Install, Update, Cancel, Remove }

    private NvidiaAction _nvidiaAction;

    /// <summary>La scheda «Supporto scheda video NVIDIA» e, se installato, «Usa la scheda anche se ha poca memoria».</summary>
    private void UpdateNvidia()
    {
        if (_nvidia is null || _current is null) return;
        var state = _nvidia.State;
        var card = Card.Value.IsCompletedSuccessfully ? Card.Value.Result : null;
        var advice = NvidiaDetection.AdviceFor(card);
        var cardLine = card is not null ? NvidiaTexts.Card(card) + "."
            : Card.Value.IsCompleted ? T("Nessuna scheda video NVIDIA trovata.", "No NVIDIA graphics card found.")
            : T("Ricerca della scheda video…", "Looking for the graphics card…");

        string status = "", description;
        double? progress = null;
        var showProgress = false;
        var enabled = true;
        _nvidiaAction = NvidiaAction.None;
        switch (state.Status)
        {
            case NvidiaStatus.Unavailable:
                description = T("Disponibile solo con l'app installata.", "Available only with the app installed.");
                break;
            case NvidiaStatus.Installed:
                status = _nvidiaSize is { } size ? T($"Installato · {ModelTexts.Size(size)}", $"Installed · {ModelTexts.Size(size)}") : T("Installato", "Installed");
                description = cardLine + advice switch
                {
                    NvidiaAdvice.ForcedOnly => T(" Meno di 6 GB: serve «Usa la scheda anche se ha poca memoria».", $" Less than 6 GB: needs “{UiTexts.ForceGpu}”."),
                    _ => "",
                };
                _nvidiaAction = NvidiaAction.Remove;
                if (_nvidiaSize is null && !_nvidiaSizePending) _ = LoadNvidiaSizeAsync();
                break;
            case NvidiaStatus.UpdateNeeded:
                // Il vecchio supporto funziona e viene usato finche' non si aggiorna: Rimuovi resta a disposizione.
                status = _nvidiaSize is { } oldSize ? T($"Da aggiornare · {ModelTexts.Size(oldSize)}", $"Update needed · {ModelTexts.Size(oldSize)}") : T("Da aggiornare", "Update needed");
                description = cardLine + T($" Da aggiornare per questa versione. Circa {NvidiaTexts.DownloadSize} da scaricare.", $" Needs an update for this version. About {NvidiaTexts.DownloadSize} to download.");
                _nvidiaAction = NvidiaAction.Update;
                if (_nvidiaSize is null && !_nvidiaSizePending) _ = LoadNvidiaSizeAsync();
                break;
            case NvidiaStatus.Queued:
                status = T("In attesa…", "Waiting…");
                description = cardLine;
                showProgress = true;
                _nvidiaAction = NvidiaAction.Cancel;
                break;
            case NvidiaStatus.Installing:
                if (state.Unpacking) status = T("Installazione in corso…", "Installing…");
                else if (state.TotalBytes is { } total)
                {
                    status = T($"{ModelTexts.Size(state.DoneBytes)} di {ModelTexts.Size(total)}", $"{ModelTexts.Size(state.DoneBytes)} of {ModelTexts.Size(total)}");
                    progress = 100.0 * state.DoneBytes / total;
                }
                else status = T("Download in corso…", "Downloading…");
                description = cardLine;
                showProgress = true;
                _nvidiaAction = NvidiaAction.Cancel;
                break;
            case NvidiaStatus.Cancelling:
                status = T("Annullamento…", "Canceling…");
                description = cardLine;
                showProgress = true;
                _nvidiaAction = NvidiaAction.Cancel;
                enabled = false;
                break;
            case NvidiaStatus.Removing:
                status = T("Rimozione…", "Removing…");
                description = cardLine;
                showProgress = true;
                _nvidiaAction = NvidiaAction.Remove;
                enabled = false;
                break;
            default:
                status = T("Non installato", "Not installed");
                description = cardLine + advice switch
                {
                    NvidiaAdvice.Recommended => T($" Consigliato. Circa {NvidiaTexts.DownloadSize} da scaricare.", $" Recommended. About {NvidiaTexts.DownloadSize} to download."),
                    NvidiaAdvice.ForcedOnly => T($" Meno di 6 GB: serve «Usa la scheda anche se ha poca memoria». Circa {NvidiaTexts.DownloadSize} da scaricare.",
                        $" Less than 6 GB: needs “{UiTexts.ForceGpu}”. About {NvidiaTexts.DownloadSize} to download."),
                    _ => "",
                };
                _nvidiaAction = NvidiaAction.Install;
                // Senza una NVIDIA il supporto non servirebbe a niente.
                enabled = card is not null;
                break;
        }
        if (state.Status is not (NvidiaStatus.Installed or NvidiaStatus.UpdateNeeded)) _nvidiaSize = null;

        NvidiaCard.Description = description;
        NvidiaStatusText.Text = status;
        NvidiaStatusText.Visibility = status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NvidiaProgress.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        NvidiaProgress.IsIndeterminate = progress is null;
        NvidiaProgress.Value = progress ?? 0;
        AutomationProperties.SetName(NvidiaProgress, status);
        NvidiaButton.Visibility = _nvidiaAction == NvidiaAction.None ? Visibility.Collapsed : Visibility.Visible;
        NvidiaButton.Content = _nvidiaAction switch
        {
            NvidiaAction.Install => T("Installa", "Install"), NvidiaAction.Update => T("Aggiorna", "Update"), NvidiaAction.Cancel => UiTexts.Cancel, _ => UiTexts.Remove,
        };
        AutomationProperties.SetName(NvidiaButton, _nvidiaAction switch
        {
            NvidiaAction.Install => T("Installa il supporto per la scheda video NVIDIA", "Install NVIDIA graphics card support"),
            NvidiaAction.Update => T("Aggiorna il supporto per la scheda video NVIDIA", "Update NVIDIA graphics card support"),
            NvidiaAction.Cancel => T("Annulla il download del supporto per la scheda video NVIDIA", "Cancel the NVIDIA graphics card support download"),
            _ => UiTexts.RemoveNvidia,
        });
        NvidiaButton.IsEnabled = enabled;
        NvidiaRemoveButton.Visibility = state.Status == NvidiaStatus.UpdateNeeded ? Visibility.Visible : Visibility.Collapsed;

        // La forzatura si propone solo con il supporto su disco (senza, il motore non vede la scheda).
        ForceGpuCard.Visibility = state.Status is NvidiaStatus.Installed or NvidiaStatus.UpdateNeeded ? Visibility.Visible : Visibility.Collapsed;
        ForceGpuToggle.IsEnabled = ChosenDevice() != "cpu";
    }

    private async Task LoadNvidiaSizeAsync()
    {
        if (_nvidia is null) return;
        _nvidiaSizePending = true;
        try { _nvidiaSize = await _nvidia.SizeAsync(); }
        finally { _nvidiaSizePending = false; }
        UpdateNvidia();
    }

    private async void OnNvidiaActionClick(object sender, RoutedEventArgs e)
    {
        if (_nvidia is null) return;
        var action = _nvidiaAction;
        try
        {
            switch (action)
            {
                case NvidiaAction.Install:
                case NvidiaAction.Update:
                    await _nvidia.Install();
                    if (_nvidia.Error is { } error)
                        Fail(action == NvidiaAction.Update
                            ? T("Supporto per la scheda video NVIDIA non aggiornato", "NVIDIA graphics card support not updated")
                            : T("Supporto per la scheda video NVIDIA non installato", "NVIDIA graphics card support not installed"), error);
                    break;
                case NvidiaAction.Cancel:
                    _nvidia.Cancel();
                    break;
                case NvidiaAction.Remove:
                    await RemoveNvidiaAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            // async void: un'eccezione qui chiuderebbe l'app.
            Program.Log($"Supporto NVIDIA, {action}: {ex}");
            Fail(OperationFailed, DetailsInLog);
        }
    }

    // «Rimuovi» accanto ad «Aggiorna» (stato «da aggiornare»).
    private async void OnNvidiaRemoveClick(object sender, RoutedEventArgs e)
    {
        try { await RemoveNvidiaAsync(); }
        catch (Exception ex)
        {
            Program.Log($"Supporto NVIDIA, Remove: {ex}");
            Fail(OperationFailed, DetailsInLog);
        }
    }

    private async Task RemoveNvidiaAsync()
    {
        if (_nvidia is null || !await ConfirmNvidiaRemoveAsync()) return;
        if (await _nvidia.RemoveAsync() is { } removeError)
            Fail(T("Supporto per la scheda video NVIDIA non rimosso", "NVIDIA graphics card support not removed"), removeError);
    }

    private async Task<bool> ConfirmNvidiaRemoveAsync()
    {
        var freed = _nvidiaSize is { } bytes ? T($" Si liberano {ModelTexts.Size(bytes)}.", $" Frees {ModelTexts.Size(bytes)}.") : "";
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = T("Rimuovere il supporto per la scheda video NVIDIA?", "Remove NVIDIA graphics card support?"),
            Content = T($"Le foto useranno il processore.{freed}", $"Photos will use the processor.{freed}"),
            PrimaryButtonText = UiTexts.Remove,
            CloseButtonText = UiTexts.Cancel,
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void OnForceGpuToggled(object sender, RoutedEventArgs e)
    {
        if (!_loading && Save(forceGpu: ForceGpuToggle.IsOn))
            _current = _current with { ForceGpu = ForceGpuToggle.IsOn };
    }

    // ---- informazioni (Fase 5) ----

    /// <summary>Versione, autore, avviso di una versione nuova, link al repository (nascosto finche' l'indirizzo e' vuoto).</summary>
    public void ShowAbout()
    {
        if (_current is null) return;
        AboutExpander.Header = AppIdentity.DisplayName;
        AboutExpander.Description = T($"Versione {AppVersion.Text}", $"Version {AppVersion.Text}");
        ShowLogo();
        AuthorNameText.Text = AppIdentity.AuthorName;
        AuthorLink.NavigateUri = new Uri(AppIdentity.AuthorUrl);
        // Come lo installa il Setup: il file sta accanto all'exe. In sviluppo non c'e' e la riga non compare.
        NoticesCard.Visibility = File.Exists(NoticesPath) ? Visibility.Visible : Visibility.Collapsed;

        // Senza indirizzo il controllo non esiste: niente interruttore che non fa nulla.
        UpdatesCard.Visibility = AppIdentity.LatestReleaseApiUrl.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (UpdatesToggle.IsOn && App.LatestUpdate is { Outcome: UpdateOutcome.NewVersion, Latest: { } release })
        {
            UpdateBar.Title = UpdateTexts.Available(release);
            var page = release.Url
                ?? (AppIdentity.RepositoryUrl.Length > 0 ? AppIdentity.RepositoryUrl.TrimEnd('/') + "/releases" : null);
            // Url e' gia' https assoluto (UpdateChecker); TryCreate perche' un indirizzo storto non deve far cadere la pagina.
            var uri = Uri.TryCreate(page, UriKind.Absolute, out var u) ? u : null;
            UpdateLink.NavigateUri = uri;
            UpdateLink.Visibility = uri is null ? Visibility.Collapsed : Visibility.Visible;
            UpdateBar.IsOpen = true;
        }
        else
        {
            UpdateBar.IsOpen = false;
        }

        SourceCard.Visibility = AppIdentity.RepositoryUrl.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (AppIdentity.RepositoryUrl.Length > 0)
        {
            SourceLink.Content = new Uri(AppIdentity.RepositoryUrl).Host + new Uri(AppIdentity.RepositoryUrl).AbsolutePath.TrimEnd('/');
            SourceLink.NavigateUri = new Uri(AppIdentity.RepositoryUrl);
        }
    }

    // Installato come .txt (il .md del repository, con un altro nome): un .txt si apre su ogni Windows.
    private static string NoticesPath => Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");

    // L'icona dell'app (Assets\AppIcon.ico, copiata accanto all'exe). Senza il file resta senza logo.
    private void ShowLogo()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(path))
                LogoIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path));
        }
        catch (Exception ex)
        {
            Program.Log($"Logo dell'app non caricato: {ex.Message}");
        }
    }

    private async void OnOpenNoticesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            // Dal Launcher di Windows e non come processo figlio: l'app vive in un Job Object che
            // chiuderebbe l'editor insieme a lei (vedi Explorer).
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(NoticesPath);
            if (!await Windows.System.Launcher.LaunchFileAsync(file))
                Fail(NoticesNotOpened, T("Nessun programma per aprire i file .txt. Il file è nella cartella dell'app: THIRD-PARTY-NOTICES.txt.",
                    "No program to open .txt files. The file is in the app folder: THIRD-PARTY-NOTICES.txt."));
        }
        catch (Exception ex)
        {
            Program.Log($"Licenze di terze parti non aperte: {ex}");
            Fail(NoticesNotOpened, DetailsInLog);
        }
    }

    private async void OnUpdatesToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var on = UpdatesToggle.IsOn;
        if (!Save(checkUpdates: on)) return;
        _current = _current with { CheckUpdates = on };
        ShowAbout();
        try
        {
            // Appena riacceso: un controllo (con il solito limite di uno al giorno).
            if (on && _checkUpdates is not null) await _checkUpdates();
        }
        catch (Exception ex)
        {
            Program.Log($"Controllo delle versioni: {ex}");
        }
    }

    // ---- menu di Esplora file ----

    // Una sola copia del testo: il valore iniziale in SettingsPage.xaml e' lo stesso (lo rimette ShowShellState).
    private static string ShellDescription => UiTexts.ShellMenuHint;

    private static string NoticesNotOpened => T("Impossibile aprire le licenze di terze parti", "Can't open the third-party licenses");

    // Acceso = registrazione presente e che punta a questa DLL e a questo exe. Va chiamato con _loading vero.
    private void ShowShellState()
    {
        ShellRegistrationState state;
        try { state = ShellIntegration.State(); }
        catch (Exception ex)
        {
            Program.Log($"Stato del menu del tasto destro non leggibile: {ex.Message}");
            state = ShellRegistrationState.Absent;
        }
        ShellToggle.IsOn = state == ShellRegistrationState.Current;
        ShellCard.Description = state == ShellRegistrationState.Other
            ? T($"La voce apre un'altra copia di {AppIdentity.DisplayName}. Attiva l'opzione per usare questa.",
                $"The option opens another copy of {AppIdentity.DisplayName}. Turn it on to use this one.")
            : ShellDescription;
    }

    private async void OnShellToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var on = ShellToggle.IsOn;
        ShellToggle.IsEnabled = false;
        try
        {
            // Copia delle DLL, registro e avviso alla shell: fuori dal thread della finestra.
            await Task.Run(() => { if (on) ShellIntegration.Register(); else ShellIntegration.Unregister(); });
            PageBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            Program.Log($"Menu del tasto destro: {(on ? "registrazione" : "rimozione")} non riuscita: {ex.Message}");
            Fail(on ? T("Impossibile aggiungere «Rimuovi sfondo» a Esplora file", "Can't add “Remove background” to File Explorer")
                    : T("Impossibile rimuovere «Rimuovi sfondo» da Esplora file", "Can't remove “Remove background” from File Explorer"),
                DetailsInLog);
        }
        finally
        {
            _loading = true;
            try { ShowShellState(); }
            finally { _loading = false; }
            ShellToggle.IsEnabled = true;
        }
    }

    // ---- salvataggio ----

    private Dictionary<string, string> ChosenModels() => PresetCombos()
        .Where(c => c.SelectedItem is ModelChoice)
        .ToDictionary(c => (string)c.Tag, c => ((ModelChoice)c.SelectedItem).Key);

    private string ChosenDevice() => (DeviceCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";

    private bool Save(string? pythonPath = null, string? menuIcons = null, bool? forceGpu = null, bool? checkUpdates = null)
    {
        try
        {
            EngineSettings.Save(_path, _catalog, ChosenModels(), ChosenDevice(), pythonPath, menuIcons, forceGpu, checkUpdates);
        }
        catch (Exception ex)
        {
            Program.Log($"Impostazioni non salvate ({_path}): {ex}");
            Fail(SaveFailedTitle, T($"Impossibile scrivere il file delle impostazioni ({_path}). Controlla che non sia di sola lettura. {DetailsInLog}",
                $"Can't write the settings file ({_path}). Check that it isn't read-only. {DetailsInLog}"));
            return false;
        }
        PageBar.IsOpen = false;
        // L'errore delle impostazioni si toglie solo se il file riletto ora e' valido.
        try
        {
            var saved = EngineSettings.Load(_path, _defaults, _catalog);
            // Salvando, le qualita' con un modello ritirato prendono quello mostrato: l'avviso decade.
            _current = _current with { RetiredModels = saved.RetiredModels };
            (_owner as MainWindow)?.ShowRetiredModels(ModelTexts.Retired(saved.RetiredModels, _catalog));
            _saved?.Invoke();
        }
        catch (InvalidOperationException ex)
        {
            // Il file riletto ora ha un errore: lo stesso avviso della finestra, qui accanto al salvataggio.
            Program.Log(ex is SettingsFileException file ? file.LogText : $"Impostazioni non leggibili: {ex}");
            Fail(SettingsErrorTitle, DetailsInLog, restore: true);
        }
        return true;
    }

    private static string SaveFailedTitle => T("Impostazione non salvata", "Setting not saved");

    // Il testo tecnico dell'eccezione sta nel log (Program.Log, scritto accanto al Fail): all'utente solo questo.
    private static string DetailsInLog => UiTexts.DetailsInLog;

    private static string SettingsErrorTitle => UiTexts.SettingsFileError;

    private static string OperationFailed => T("Operazione non riuscita", "Operation failed");

    // restore: la barra offre «Ripristina impostazioni» (solo per il file di configurazione rotto).
    private void Fail(string title, string message, bool restore = false)
    {
        PageBar.Title = title;
        PageBar.Message = message;
        RestoreButton.Visibility = restore ? Visibility.Visible : Visibility.Collapsed;
        PageBar.IsOpen = true;
    }

    /// <summary>
    /// «Ripristina impostazioni» (barra della finestra e di questa pagina): dopo una conferma riscrive il file con i
    /// valori predefiniti, toglie l'errore e rilegge la pagina.
    /// </summary>
    public async Task RestoreAsync()
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = T("Ripristinare le impostazioni?", "Restore settings?"),
                Content = T($"Il file attuale viene salvato come {Path.GetFileName(EngineSettings.BackupPath(_path))}.",
                    $"The current file is saved as {Path.GetFileName(EngineSettings.BackupPath(_path))}."),
                PrimaryButtonText = UiTexts.Restore,
                CloseButtonText = UiTexts.Cancel,
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            EngineSettings.ResetFile(_path);
            Program.Log($"Impostazioni ripristinate ai valori predefiniti ({_path}); il file di prima è in {EngineSettings.BackupPath(_path)}.");
            (_owner as MainWindow)?.ClearSettingsError();
            Refresh();
        }
        catch (Exception ex)
        {
            // Chi chiama e' un gestore async void: un'eccezione qui chiuderebbe l'app.
            Program.Log($"Ripristino delle impostazioni non riuscito ({_path}): {ex}");
            var message = T($"Impossibile scrivere il file delle impostazioni ({_path}). {DetailsInLog}", $"Can't write the settings file ({_path}). {DetailsInLog}");
            // La pagina puo' essere nascosta (il pulsante e' nella barra della finestra): l'errore va dove l'utente ha cliccato.
            var title = T("Impostazioni non ripristinate", "Settings not restored");
            if (Visibility == Visibility.Visible || _owner is not MainWindow window) Fail(title, message);
            else window.ShowNotice(title, message);
        }
    }

    private async void OnRestoreClick(object sender, RoutedEventArgs e) => await RestoreAsync();

    private void OnModelChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateDescriptions();
        if (_loading) return;
        Save();
        // Il modello lasciato puo' diventare rimovibile, quello scelto no.
        UpdateModels();
    }

    private void OnDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        // Con «Solo processore» la forzatura non conta: resta com'e' ma spenta.
        ForceGpuToggle.IsEnabled = ChosenDevice() != "cpu";
        if (!_loading) Save();
    }

    // Il colore delle icone del menu: l'estensione lo rilegge dal file a ogni menu aperto.
    private void OnMenuIconsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && (MenuIconsCombo.SelectedItem as ComboBoxItem)?.Tag is string value) Save(menuIcons: value);
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        // Modelli e dispositivo tornano ai predefiniti; il Python non si tocca.
        _loading = true;
        try
        {
            foreach (var combo in PresetCombos())
            {
                // Il predefinito anche se non scaricato: le voci del menu si rifanno qui sotto.
                var key = ModelCatalog.DefaultModels[(string)combo.Tag];
                if (combo.ItemsSource is IReadOnlyList<ModelChoice> items && items.All(c => c.Key != key))
                    combo.ItemsSource = items.Concat(_catalog.Choices.Where(c => c.Key == key)).ToList();
                combo.SelectedItem = (combo.ItemsSource as IReadOnlyList<ModelChoice>)?.FirstOrDefault(c => c.Key == key);
            }
            DeviceCombo.SelectedIndex = 0;
            // Il Python non si ripristina: la casella torna solo a mostrare quello in uso.
            PythonBox.Text = _current.PythonPath;
        }
        finally
        {
            _loading = false;
        }
        Save();
        UpdateModels();
    }

    // ---- Python per l'elaborazione ----

    private void OnPythonKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) CommitPython();
    }

    private void OnPythonLostFocus(object sender, RoutedEventArgs e) => CommitPython();

    private void CommitPython()
    {
        var text = PythonBox.Text.Trim();
        if (text == _current.PythonPath) return;
        if (!File.Exists(text))
        {
            // Il file non si tocca; la casella resta com'e' cosi' l'utente vede cosa ha scritto.
            Fail(SaveFailedTitle, text.Length == 0
                ? T("Indica il percorso di python.exe. Python non è stato cambiato.", "Enter the path to python.exe. Python wasn't changed.")
                : T($"Impossibile trovare {text}. Python non è stato cambiato.", $"Can't find {text}. Python wasn't changed."));
            return;
        }
        if (Save(text))
            _current = _current with { PythonPath = text };
    }

    private async void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add(".exe");
            // App senza pacchetto: il selettore ha bisogno della finestra a cui appartiene.
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(_owner));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            PythonBox.Text = file.Path;
            CommitPython();
        }
        catch (Exception ex)
        {
            // async void: un'eccezione qui chiuderebbe l'app.
            Program.Log($"«Sfoglia» non aperto: {ex}");
            Fail(T("Impossibile aprire «Sfoglia»", "Can't open “Browse”"), DetailsInLog);
        }
    }

    // ---- log ----

    private async void OnOpenLogsClick(object sender, RoutedEventArgs e)
    {
        var error = await Explorer.OpenFolderAsync(_current.LogDirectory);
        if (error is not null) Fail(T("Impossibile aprire la cartella dei log", "Can't open the logs folder"), error);
    }
}
