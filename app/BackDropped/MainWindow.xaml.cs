using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using BackDropped.Core;
using Windows.Graphics;
using static BackDropped.Core.Lang;

namespace BackDropped;

public sealed partial class MainWindow : Window
{
    // Spec §8 lascia la durata a chi costruisce: abbastanza per leggere "Fatto" e reagire.
    private const int CountdownSeconds = 5;

    private readonly HashSet<Batch> _batches = [];
    private readonly DispatcherQueueTimer _countdown;
    private readonly DispatcherQueueTimer _progressTimer;
    private QueueController? _controller;
    private string? _settingsError;
    private int _secondsLeft;
    private ContentDialog? _closeDialog;
    private bool _allowClose;
    private bool _closed;
    // R12: richieste arrivate dopo la conferma di chiusura, mentre si aspetta il motore.
    private readonly List<PendingActivation> _heldDuringClose = [];
    private bool _settingsOpen;
    private bool _summaryQueued;
    private int _finishedCancelled;
    private string? _batchLogPath;

    public MainWindow(BatchQueue queue)
    {
        Queue = queue;
        InitializeComponent();
        // I testi dello XAML (x:Bind a UiTexts) subito, non alla prima attivazione: altrimenti coprirebbero
        // quelli che la finestra scrive prima di comparire.
        Bindings.Update();
        // Il nome dell'app sta in un posto solo (AppIdentity, Fase 5).
        Title = AppIdentity.DisplayName;
        AppTitleBar.Title = AppIdentity.DisplayName;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // Percorso assoluto: lanciata da Esplora file o dalla shell extension la cartella corrente
        // non e' quella dell'exe, e un percorso relativo non troverebbe l'icona (R10).
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        ResizeForContent();
        AppWindow.Closing += OnAppWindowClosing;
        // Chiusa la finestra (anche dal conto alla rovescia) il processo sta per uscire: una
        // richiesta arrivata adesso non deve far partire un motore che il Job Object uccidera'.
        Closed += (_, _) =>
        {
            _closed = true;
            IsClosing = true;
        };

        _countdown = DispatcherQueue.CreateTimer();
        _countdown.Interval = TimeSpan.FromSeconds(1);
        _countdown.IsRepeating = true;
        _countdown.Tick += OnCountdownTick;

        // La barra avanza anche fra un evento e l'altro del motore (BatchQueue.Tick): il timer
        // gira solo finche' c'e' un file in lavorazione, a coda ferma non sveglia nessuno.
        _progressTimer = DispatcherQueue.CreateTimer();
        _progressTimer.Interval = TimeSpan.FromMilliseconds(400);
        _progressTimer.IsRepeating = true;
        _progressTimer.Tick += (_, _) =>
        {
            if (_controller?.Tick() != true) _progressTimer.Stop();
        };

        // "Un clic nella finestra lo ferma" (spec §5.1): anche i clic che un controllo ha gia'
        // gestito, come quelli sui pulsanti; e i tasti, per chi usa la tastiera.
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => StopCountdown("clic nella finestra")), true);
        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, _) => StopCountdown("tasto premuto")), true);

        Queue.Jobs.CollectionChanged += OnJobsChanged;
        UpdateSummary();
    }

    public BatchQueue Queue { get; }

    /// <summary>
    /// Vero da quando l'utente ha confermato la chiusura (il motore sta uscendo e nessun lotto
    /// parte) o da quando la finestra si e' chiusa. Una richiesta arrivata durante l'attesa del
    /// motore non si perde (R12): resta da parte e, a motore fermo, la finestra non si chiude ma
    /// riapre la coda e la esegue. Si perde solo una richiesta arrivata a finestra gia' chiusa,
    /// cioe' nei millisecondi prima che il processo esca (con una riga nel log).
    /// </summary>
    public bool IsClosing { get; private set; }

    /// <summary>Il controller nasce dopo la finestra (gli serve il suo dispatcher): si aggancia qui.</summary>
    public void Attach(QueueController controller)
    {
        _controller = controller;
        // Gli eventi del controller arrivano gia' sul thread della finestra (contesto ui).
        controller.PropertyChanged += (_, _) => UpdateStatus();
        controller.Finished += OnQueueFinished;
        UpdateStatus();
    }

    /// <summary>Collega la pagina delle impostazioni al file e alle cartelle dell'app.</summary>
    public void InitializeSettings(string settingsPath, EngineSettings defaults) =>
        SettingsView.Initialize(settingsPath, defaults, this, ClearSettingsError);

    private NvidiaManager? _nvidia;

    /// <summary>Il supporto NVIDIA e il controllo delle versioni per la pagina delle impostazioni (Fase 5).</summary>
    public void AttachNvidia(NvidiaManager nvidia, Func<Task> checkUpdates)
    {
        _nvidia = nvidia;
        SettingsView.AttachNvidia(nvidia, checkUpdates);
    }

    /// <summary>Finito un controllo delle versioni: la pagina delle impostazioni, se aperta, lo mostra.</summary>
    public void OnUpdateChecked() => SettingsView.ShowAbout();

    /// <summary>La gestione dei modelli per la pagina delle impostazioni (Fase 2e).</summary>
    public void AttachModels(ModelManager models, Func<bool, Task<CatalogUpdateResult>> checkCatalog) =>
        SettingsView.AttachModels(models, checkCatalog);

    /// <summary>E' stato adottato un catalogo nuovo: la pagina delle impostazioni, se aperta, lo mostra.</summary>
    public void OnCatalogChanged()
    {
        if (_settingsOpen) SettingsView.Refresh();
    }

    /// <summary>
    /// Modelli scelti che il catalogo non propone piu' (review I3): avviso informativo, mai un errore;
    /// testo vuoto lo chiude. Non ferma la chiusura automatica: le foto sono andate avanti col predefinito.
    /// </summary>
    public void ShowRetiredModels(string text)
    {
        RetiredBar.Message = text;
        RetiredBar.IsOpen = text.Length > 0;
    }

    /// <summary>Le impostazioni ora si leggono (o sono state riscritte): l'errore di prima non vale piu'.</summary>
    public void ClearSettingsError()
    {
        _settingsError = null;
        SettingsBar.IsOpen = false;
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => ShowSettingsPage(true);

    private void OnSettingsBackRequested(TitleBar sender, object args) => ShowSettingsPage(false);

    // Stessa finestra, stesso motore: la coda continua a lavorare mentre la pagina e' aperta.
    private void ShowSettingsPage(bool show)
    {
        if (show) SettingsView.Refresh();
        SettingsView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        QueueView.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        AppTitleBar.IsBackButtonVisible = show;
        SettingsButton.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        // Il riepilogo e "Annulla tutto" parlano della coda: nella pagina delle impostazioni non servono.
        _settingsOpen = show;
        UpdateHeaderVisibility();
    }

    // La testata ("N di M" e "Annulla tutto") parla della coda: sparisce nella pagina delle Impostazioni
    // e con la coda vuota (un pulsante disattivato senza niente da annullare e' solo rumore).
    private void UpdateHeaderVisibility()
    {
        var visible = !_settingsOpen && Queue.Jobs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SummaryText.Visibility = visible;
        CancelAllButton.Visibility = visible;
    }

    /// <summary>Impostazioni rotte: resta in vista finche' l'app e' aperta, nessun altro avviso la copre.</summary>
    public void ShowSettingsError(string message)
    {
        // message e' il testo che ogni lotto porta sulle sue righe (vedi OnBatchChanged); la barra ha il titolo
        // e rimanda al log, dove sta il motivo tecnico (lo scrive App).
        _settingsError = message;
        SettingsBar.Message = UiTexts.DetailsInLog;
        SettingsBar.IsOpen = true;
    }

    // «Ripristina impostazioni»: la conferma e la riscrittura sono della pagina, che le usa anche nella sua barra.
    private async void OnRestoreSettingsClick(object sender, RoutedEventArgs e) => await SettingsView.RestoreAsync();

    /// <summary>
    /// Una richiesta arrivata da un lancio (solo dal thread della UI). L'utente vuole la finestra:
    /// niente chiusura automatica, e se sta decidendo se chiudere la domanda decade (il lavoro
    /// nuovo si accoda e basta). A chiusura gia' confermata la richiesta aspetta il motore (R12).
    /// </summary>
    public void Accept(PendingActivation activation)
    {
        var files = activation.Request?.Files.Count ?? 0;
        if (_closed)
        {
            Program.Log($"Richiesta persa: arrivata a finestra chiusa ({files} file).");
            return;
        }
        if (IsClosing)
        {
            Program.Log($"Richiesta tenuta da parte: arrivata durante la chiusura ({files} file).");
            _heldDuringClose.Add(activation);
            UpdateStatus();
        }
        else
        {
            StopCountdown("richiesta nuova");
            // Anche la barra «Fatto» senza conto alla rovescia (download in corso) riguarda la tornata di prima.
            CountdownBar.IsOpen = false;
            ResultBar.IsOpen = false;
            _closeDialog?.Hide();
            Apply(activation);
        }
        // Un lancio successivo porta la finestra gia' aperta in primo piano.
        Activate();
    }

    private void Apply(PendingActivation activation)
    {
        if (activation.Request is { } request)
        {
            Program.Log($"Richiesta ricevuta: {request.Preset}, {request.Files.Count} file.");
            _controller!.Enqueue(request);
            // Foto nuove: l'utente vuole vederle lavorare, anche se aveva aperto le Impostazioni.
            if (SettingsView.Visibility == Visibility.Visible) ShowSettingsPage(false);
        }
        else if (activation.Error is { } error)
        {
            Program.Log($"Richiesta scartata: {error}");
            ShowNotice(T("Impossibile aggiungere le foto", "Can't add the photos"), error);
        }
        else if (SettingsView.Visibility != Visibility.Visible)
        {
            // Senza richiesta e senza errore e' un lancio nudo (per esempio dal menu Start): la
            // finestra e' gia' davanti (Accept) e si apre sulle Impostazioni; Indietro mostra la coda.
            ShowSettingsPage(true);
        }
    }

    internal void ShowNotice(string title, string message)
    {
        NoticeBar.Title = title;
        NoticeBar.Message = message;
        NoticeBar.IsOpen = true;
    }

    // ---- Lista e testata ----

    private void OnJobsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (FileJob job in e.OldItems) job.PropertyChanged -= OnJobChanged;
        if (e.NewItems is not null)
        {
            foreach (FileJob job in e.NewItems)
            {
                job.PropertyChanged += OnJobChanged;
                // Il messaggio d'errore di lotto (fatale, motore morto, avvio fallito) sta sul Batch.
                if (_batches.Add(job.Batch)) job.Batch.PropertyChanged += OnBatchChanged;
            }
        }
        ScheduleSummary();
    }

    private void OnJobChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Progress ed EtaSeconds cambiano di continuo e non toccano la testata.
        if (e.PropertyName is nameof(FileJob.Status) or nameof(FileJob.Elapsed)) ScheduleSummary();
        if (sender is FileJob { Status: JobStatus.Running } && !_progressTimer.IsRunning) _progressTimer.Start();
    }

    private void OnBatchChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not Batch batch || batch.ErrorMessage is not { } message) return;
        if (e.PropertyName is not (nameof(Batch.ErrorMessage) or nameof(Batch.LogPath))) return;
        // Con le impostazioni rotte ogni lotto fallisce con lo stesso testo, gia' in vista sopra.
        if (_settingsError is not null && message.Contains(_settingsError)) return;

        // Il percorso del log arriva all'uscita del motore, dopo il messaggio: il pulsante "Apri log"
        // compare appena si sa (niente percorso nel testo).
        BatchBar.Message = message;
        _batchLogPath = batch.LogPath;
        OpenLogButton.Visibility = _batchLogPath is null ? Visibility.Collapsed : Visibility.Visible;
        BatchBar.IsOpen = true;
    }

    // Un'ondata di cambi (un lotto da mille foto aggiunto, un fatale che chiude tutte le righe) arriva come
    // mille notifiche: la testata si ricalcola una volta sola, quando il thread della UI ha finito l'ondata.
    private void ScheduleSummary()
    {
        if (_summaryQueued) return;
        _summaryQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _summaryQueued = false;
            if (!_closed) UpdateSummary();
        });
        if (!_summaryQueued) UpdateSummary();
    }

    // "<fatti> di <totale> · ~<tempo>": i file annullati non contano, gli errori si' (sono finiti).
    private void UpdateSummary()
    {
        var jobs = Queue.Jobs;
        int total = 0, finished = 0, left = 0, done = 0;
        var doneSeconds = 0.0;
        var canSkip = false;
        foreach (var j in jobs)
        {
            var status = j.Status;
            if (status != JobStatus.Cancelled) total++;
            if (status is JobStatus.Done or JobStatus.Error) finished++;
            if (status is JobStatus.Waiting or JobStatus.Running or JobStatus.Cancelling) left++;
            if (status == JobStatus.Done && j.Elapsed is { } elapsed) { done++; doneSeconds += elapsed.TotalSeconds; }
            canSkip |= FileJobView.CanSkip(status);
        }

        var text = total == 0 ? "" : T($"{finished} di {total}", $"{finished} of {total}");
        // La stima c'e' solo dopo la prima foto finita: come BatchQueue.EstimateRemaining, media dei tempi per le rimaste.
        if (left > 0 && done > 0)
            text += T($" · {FileJobView.RoughDuration(TimeSpan.FromSeconds(doneSeconds / done * left))} rimanenti",
                $" · {FileJobView.RoughDuration(TimeSpan.FromSeconds(doneSeconds / done * left))} left");
        SummaryText.Text = text;

        CancelAllButton.IsEnabled = !IsClosing && canSkip;
        EmptyText.Visibility = jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateHeaderVisibility();
    }

    private void UpdateStatus()
    {
        var text = !IsClosing ? _controller?.StatusLine
            : _heldDuringClose.Count > 0 ? T("Nuove foto: la finestra resta aperta.", "New photos: the window stays open.")
            : T("Interruzione in corso…", "Stopping…");
        StatusText.Text = text ?? "";
        StatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---- Interazioni ----

    // Senza un nome la riga si annuncerebbe come "BackDropped.Core.FileJob" (ToString):
    // la si chiama col file che produce, come il testo in grassetto.
    private void OnJobContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is FileJob job)
            AutomationProperties.SetName(args.ItemContainer, FileJobView.OutputName(job.OutputPath));
    }

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        if (JobFrom(sender) is { } job) _controller?.SkipJob(job);
    }

    private void OnCancelAllClick(object sender, RoutedEventArgs e) => _controller?.CancelAll();

    private void OnJobDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => Reveal(JobFrom(e.OriginalSource));

    // Lo stesso del doppio clic per chi usa la tastiera: Invio sulla riga.
    private void OnJobKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        if (JobFrom(e.OriginalSource) is { Status: JobStatus.Done } job)
        {
            Reveal(job);
            e.Handled = true;
        }
    }

    private void Reveal(FileJob? job)
    {
        if (job is not { Status: JobStatus.Done }) return;
        if (Explorer.ShowFile(job.OutputPath) is { } error) ShowNotice(T("Impossibile aprire Esplora file", "Can't open File Explorer"), error);
    }

    // Dal punto toccato risale alla riga: la sorgente puo' essere un testo, l'icona o il contenitore.
    private FileJob? JobFrom(object? source)
    {
        for (var d = source as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is ListViewItem item) return JobList.ItemFromContainer(item) as FileJob;
        }
        return null;
    }

    // ---- Fine e chiusura (spec §5.1) ----

    private void OnQueueFinished(object? sender, QueueFinishedEventArgs e)
    {
        // Con la domanda di chiusura aperta, chiudersi da soli scavalcherebbe la risposta: se
        // l'utente sceglie Continua decide OnAppWindowClosing, guardando la coda e non questo evento.
        if (_closeDialog is not null)
        {
            Program.Log("Coda finita con la domanda di chiusura aperta: decide la risposta.");
            return;
        }
        TryStartCountdown();
    }

    // L'unica decisione del "Fatto", a fine coda e alla chiusura della domanda con Continua: dipende
    // dallo stato (coda ferma, righe non ancora annunciate) e non da quale evento arriva prima.
    private void TryStartCountdown()
    {
        // Con almeno un errore la finestra resta aperta, cosi' l'utente legge che cosa e' successo:
        // anche un errore che non sta su una riga (richiesta non valida, lotto, impostazioni)
        // e che l'utente non ha ancora chiuso. Gli errori sulle righe li guarda TakeFinishedRun.
        if (IsClosing) return;
        // Errori propri delle righe di questa tornata (F5): un avviso dice quante foto non sono riuscite.
        // Conta solo le righe non ancora annunciate (un errore vecchio non si riannuncia) e non dipende
        // da una barra di lotto rimasta aperta; vale anche se la coda e' finita con la domanda di chiusura
        // aperta e l'utente ha scelto Continua. Gli errori di lotto li spiega la loro barra.
        if (_controller?.TakeFailedRun() is { RowFailed: > 0 } failed)
        {
            ResultBar.Title = QueueTexts.FailedTitle(failed.RowFailed);
            ResultBar.Message = QueueTexts.FailedMessage(failed.Done);
            ResultBar.IsOpen = true;
        }
        if (NoticeBar.IsOpen || BatchBar.IsOpen || SettingsBar.IsOpen) return;
        // Null con lavoro in corso o in attesa (chiudersi da soli lo interromperebbe senza
        // conferma) o con un errore su una riga.
        if (_controller?.TakeFinishedRun() is not { } run) return;
        // Niente di pronto (tutto annullato, o tornata gia' annunciata): non c'e' nessun "Fatto"
        // da annunciare, e chiudersi da soli sembrerebbe un errore. La finestra resta.
        if (run.Done == 0) return;
        CountdownBar.Title = QueueTexts.FinishedTitle(run.Done);
        // Un download che gira accanto alle foto (supporto NVIDIA) non si interrompe chiudendo da soli: la barra
        // «Fatto» compare lo stesso, ma senza conto alla rovescia (al primo scatto sparirebbe, OnCountdownTick) e
        // con la X: la finestra resta aperta finche' il download non finisce o l'utente la chiude.
        if (_controller.HasDownloadTask)
        {
            CountdownBar.Message = QueueTexts.FinishedMessage(run.Cancelled);
            CountdownBar.IsClosable = true;
            StayOpenButton.Visibility = Visibility.Collapsed;
            CountdownBar.IsOpen = true;
            Program.Log($"Coda finita: {run.Done} pronte, {run.Cancelled} annullate. Download in corso: la finestra resta aperta, senza conto alla rovescia.");
            return;
        }
        _finishedCancelled = run.Cancelled;
        _secondsLeft = CountdownSeconds;
        CountdownBar.IsClosable = false;
        StayOpenButton.Visibility = Visibility.Visible;
        UpdateCountdown();
        CountdownBar.IsOpen = true;
        _countdown.Start();
        Program.Log($"Coda finita: {run.Done} pronte, {run.Cancelled} annullate. Conto alla rovescia di {CountdownSeconds} s.");
    }

    private void OnCountdownTick(DispatcherQueueTimer sender, object args)
    {
        // Close() non passa da AppWindow.Closing, quindi niente conferma: se nel frattempo e'
        // partito un lotto, il conto alla rovescia decade invece di uccidere il motore.
        if (_controller?.IsBusy == true)
        {
            StopCountdown("lotto partito");
            return;
        }
        // Un download (modello o supporto NVIDIA) partito a conto alla rovescia gia' avviato non si interrompe
        // chiudendo da soli; «modelli» (a ogni apertura delle Impostazioni) e «rimuovi» durano pochi secondi e non contano.
        if (_controller?.HasDownloadTask == true)
        {
            StopCountdown("download in corso o in attesa");
            return;
        }
        _secondsLeft--;
        if (_secondsLeft > 0)
        {
            UpdateCountdown();
            return;
        }
        _countdown.Stop();
        Program.Log("Chiusura automatica: coda finita senza errori.");
        Close();
    }

    private void UpdateCountdown() =>
        CountdownBar.Message = QueueTexts.CountdownMessage(_finishedCancelled, _secondsLeft);

    private void OnOpenSettingsFromBarClick(object sender, RoutedEventArgs e) => ShowSettingsPage(true);

    private async void OnOpenLogClick(object sender, RoutedEventArgs e)
    {
        if (_batchLogPath is not { } log) return;
        if (await Explorer.OpenFileAsync(log) is { } error) ShowNotice(T("Impossibile aprire il log", "Can't open the log"), error);
    }

    private void OnStayOpenClick(object sender, RoutedEventArgs e) => StopCountdown("Mantieni aperta");

    // Il motivo va nel log: un conto alla rovescia sparito senza chiusura si spiega da li'.
    private void StopCountdown(string reason)
    {
        if (!_countdown.IsRunning) return;
        _countdown.Stop();
        CountdownBar.IsOpen = false;
        Program.Log($"Conto alla rovescia fermato: {reason}.");
    }

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            Program.Log("Chiusura della finestra.");
            return;
        }
        // Chiusura gia' confermata: decide l'attesa del motore qui sotto, anche se il motore e'
        // appena uscito e la coda non lo sa ancora (potrebbero esserci richieste da parte).
        if (IsClosing)
        {
            args.Cancel = true;
            return;
        }
        if (_controller is { IsBusy: false, HasEngineTask: true } idle)
        {
            // Solo un comando del motore. Per un download si chiede conferma (riprende la prossima
            // volta); «modelli» e «rimuovi» si annullano senza domande. Il motore riceve «cancel» e si
            // aspetta che esca, ma al massimo EngineExitLimit: poi chiude il Job Object.
            args.Cancel = true;
            if (_closeDialog is not null) return;
            if (idle.HasDownloadTask)
            {
                StopCountdown("domanda di chiusura");
                // Il supporto NVIDIA (pip) non riprende: ricomincia dall'inizio.
                var nvidia = _nvidia?.State.Status is NvidiaStatus.Queued or NvidiaStatus.Installing or NvidiaStatus.Cancelling;
                _closeDialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = T("Interrompere il download?", "Stop the download?"),
                    Content = nvidia
                        ? T("Il download del supporto per la scheda video NVIDIA non è finito e ripartirà dall'inizio.",
                            "The NVIDIA graphics card support download isn't finished and will start over.")
                        : T("Il download del modello non è finito. Riprenderà da dove si è fermato.",
                            "The model download isn't finished. It will resume where it stopped."),
                    PrimaryButtonText = T("Interrompi e chiudi", "Stop and close"),
                    CloseButtonText = T("Continua il download", "Continue download"),
                    DefaultButton = ContentDialogButton.Close,
                };
                var answer = await ShowCloseDialogAsync();
                if (answer != ContentDialogResult.Primary)
                {
                    Program.Log("Domanda di chiusura durante un download: si continua.");
                    return;
                }
            }
            Program.Log("Chiusura con un comando dei modelli in corso: annullo e aspetto il motore.");
            IsClosing = true;
            UpdateStatus();
            await WaitShutdown(idle, EngineExitLimit);
            if (_heldDuringClose.Count > 0)
            {
                // R12 anche qui: foto arrivate durante l'attesa, la finestra resta e le elabora.
                IsClosing = false;
                idle.Resume();
                var held = _heldDuringClose.ToList();
                _heldDuringClose.Clear();
                foreach (var activation in held) Apply(activation);
                UpdateSummary();
                UpdateStatus();
                return;
            }
            _allowClose = true;
            Close();
            return;
        }
        if (_controller is not { IsBusy: true } controller)
        {
            Program.Log("Chiusura della finestra.");
            return;
        }

        // Da qui in poi la chiusura la decide questo metodo, dopo la conferma e l'uscita del motore.
        args.Cancel = true;
        if (_closeDialog is not null) return;

        StopCountdown("domanda di chiusura");
        _closeDialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = T("Interrompere la rimozione dello sfondo?", "Stop removing backgrounds?"),
            Content = T("Le foto non ancora pronte non verranno completate. "
                + "Quelle già pronte restano salvate.",
                "Photos not yet ready won't be completed. "
                + "Those already ready stay saved.")
                // Il download del supporto NVIDIA gira accanto alle foto (non e' «in attesa»): si dice quale download si perde.
                + (!controller.HasDownloadTask ? ""
                    : _nvidia?.State.Status is NvidiaStatus.Queued or NvidiaStatus.Installing or NvidiaStatus.Cancelling
                        ? T(" Verrà annullato anche il download del supporto per la scheda video NVIDIA.",
                            " The NVIDIA graphics card support download will also be canceled.")
                        : T(" Verrà annullato anche il download del modello in attesa.",
                            " The waiting model download will also be canceled.")),
            PrimaryButtonText = T("Interrompi e chiudi", "Stop and close"),
            CloseButtonText = T("Continua l'elaborazione", "Continue processing"),
            DefaultButton = ContentDialogButton.Close,
        };
        var result = await ShowCloseDialogAsync();
        // Annullata dall'utente, o chiusa da Accept perche' e' arrivata una richiesta.
        if (result != ContentDialogResult.Primary)
        {
            Program.Log("Domanda di chiusura: si continua.");
            // Se la coda si e' fermata col dialogo aperto il "Fatto" spetta adesso. Si decide dallo
            // stato e non da un Finished conservato: vale anche se Finished e' arrivato prima,
            // dopo o mai. Con lavoro nuovo in corso o in attesa non parte niente.
            TryStartCountdown();
            return;
        }

        Program.Log("Chiusura confermata con lavoro in corso: annullo e aspetto il motore.");
        IsClosing = true;
        UpdateSummary();
        UpdateStatus();
        // Le righe passano ad Annullamento… e il motore esce fra uno stadio e l'altro, senza
        // lasciare file a meta' (spec §5.1): si aspetta lui, poi si chiude davvero.
        await WaitShutdown(controller, BatchExitLimit);

        // R12: durante l'attesa e' arrivato un lancio nuovo. L'utente lo vuole eseguito, quindi
        // la chiusura decade: la coda riparte (sempre un motore alla volta) e la finestra resta.
        // La chiave d'istanza non e' mai stata rilasciata, quindi un secondo motore non puo' nascere.
        if (_heldDuringClose.Count > 0)
        {
            Program.Log($"Chiusura annullata: richieste arrivate durante l'attesa del motore ({_heldDuringClose.Count}).");
            IsClosing = false;
            controller.Resume();
            var held = _heldDuringClose.ToList();
            _heldDuringClose.Clear();
            foreach (var activation in held) Apply(activation);
            UpdateSummary();
            UpdateStatus();
            return;
        }
        _allowClose = true;
        Close();
    }

    /// <summary>
    /// Mostra <see cref="_closeDialog"/>. WinUI ammette un solo ContentDialog aperto per volta: se le
    /// Impostazioni ne hanno uno aperto («Rimuovere…?», «Ripristinare…?») lo si chiude prima (vale
    /// come «Annulla»). Se lo stesso ShowAsync fallisce la chiusura non avviene: si scrive nel log e si
    /// risponde None, come se l'utente avesse scelto di continuare.
    /// </summary>
    private async Task<ContentDialogResult> ShowCloseDialogAsync()
    {
        try
        {
            await HideOpenDialogsAsync();
            return await _closeDialog!.ShowAsync();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            Program.Log($"Domanda di chiusura non mostrata: {ex.Message}");
            return ContentDialogResult.None;
        }
        finally
        {
            _closeDialog = null;
        }
    }

    private async Task HideOpenDialogsAsync()
    {
        var open = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
            .Select(popup => popup.Child)
            .OfType<ContentDialog>()
            .Where(dialog => !ReferenceEquals(dialog, _closeDialog))
            .ToList();
        foreach (var dialog in open)
        {
            var closed = new TaskCompletionSource();
            void OnClosed(ContentDialog d, ContentDialogClosedEventArgs e) => closed.TrySetResult();
            dialog.Closed += OnClosed;
            dialog.Hide();
            // Hide chiude in modo asincrono: un secondo ShowAsync prima del Closed fallirebbe.
            await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(2)));
            dialog.Closed -= OnClosed;
            Program.Log("Finestra di dialogo delle Impostazioni chiusa per la domanda di chiusura.");
        }
    }

    // Un download bloccato su una rete che non risponde potrebbe non vedere mai il «cancel».
    private static readonly TimeSpan EngineExitLimit = TimeSpan.FromSeconds(10);
    // Un lotto esce fra uno stadio e l'altro: una foto grande in salvataggio puo' superare i 10 s, e
    // chiuderlo li' lascerebbe un foto_cutout.png.tmp (il motore lo toglie al lotto successivo).
    private static readonly TimeSpan BatchExitLimit = TimeSpan.FromSeconds(30);

    private static async Task WaitShutdown(QueueController controller, TimeSpan limit)
    {
        var shutdown = controller.ShutdownAsync();
        if (await Task.WhenAny(shutdown, Task.Delay(limit)) != shutdown)
            Program.Log($"Il motore non è uscito entro {limit.TotalSeconds:0} s: chiusura lo stesso (il Job Object lo termina).");
    }

    // Una finestra compatta come quella di FileConverter: la lista non ha bisogno di mezzo schermo.
    private void ResizeForContent()
    {
        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        if (scale <= 0) scale = 1;
        AppWindow.Resize(new SizeInt32((int)(720 * scale), (int)(480 * scale)));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
