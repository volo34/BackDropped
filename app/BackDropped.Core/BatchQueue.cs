using System.Collections.ObjectModel;

namespace BackDropped.Core;

public sealed record EnqueueResult(Batch? Added, IReadOnlyList<FileJob> Superseded);

/// <summary>
/// Coda dei lotti, senza UI e senza thread. <see cref="Jobs"/> e' la lista piatta mostrata
/// all'utente; i lotti restano dietro le quinte perche' il motore ne esegue uno alla volta.
/// </summary>
public sealed class BatchQueue
{
    // Quota massima di uno stadio che il solo tempo puo' riempire: se lo stadio dura piu' del
    // misurato la barra si ferma qui e aspetta l'evento vero, invece di arrivare in fondo e mentire.
    private const double TimeFractionCap = 0.9;

    private readonly List<Batch> _batches = [];
    private readonly Func<DateTime> _now;
    private int _nextId = 1;

    /// <param name="now">Orologio per la barra a tempo; i test ne passano uno finto.</param>
    public BatchQueue(Func<DateTime>? now = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
    }

    public ObservableCollection<FileJob> Jobs { get; } = [];

    public bool HasErrors => Jobs.Any(j => j.Status == JobStatus.Error);

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public EnqueueResult Enqueue(LaunchRequest request)
    {
        var batch = new Batch(_nextId, request.Preset);
        var superseded = new List<FileJob>();
        var rejected = false;

        // Indici del lavoro vivo (in attesa, in lavorazione o in annullamento), costruiti una volta:
        // per percorso d'ingresso e per file d'uscita, senza scorrere tutta la lista a ogni file.
        var byInput = new Dictionary<string, List<FileJob>>(StringComparer.OrdinalIgnoreCase);
        var byOutput = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var j in Jobs.Where(j => j.Status is JobStatus.Waiting or JobStatus.Running or JobStatus.Cancelling))
            Register(j);

        foreach (var file in request.Files)
        {
            var live = byInput.TryGetValue(file, out var list) ? list : [];

            // Stesso file ancora in attesa con altro preset: vale l'ultima scelta dell'utente.
            // Se e' gia' partito o finito non si tocca: il nuovo si accoda e basta. Va fatto prima
            // del controllo dei doppioni: con lo stesso preset gia' in lavorazione e un altro in
            // attesa dietro, l'ultima richiesta deve togliere quello in attesa (altrimenti il
            // ritaglio finale sarebbe del preset chiesto prima).
            // Dalla lista e dai lotti si tolgono tutti insieme dopo il giro (vedi RemoveSuperseded):
            // uno alla volta sarebbe una scansione della lista per ogni foto rilanciata.
            foreach (var old in live.Where(j => j.Preset != request.Preset && j.Status == JobStatus.Waiting).ToList())
            {
                live.Remove(old);
                superseded.Add(old);
            }

            // Stesso file e stesso preset gia' in lavorazione o in attesa: non si rifa'. Uno in
            // Annullamento… invece non conta (R13): l'utente lo rilancia proprio perche' lo vuole.
            if (live.Any(j => j.Preset == request.Preset && j.Status is JobStatus.Waiting or JobStatus.Running))
                continue;

            var job = new FileJob(file, request.Preset, batch);

            // Un altro file vivo con lo stesso file d'uscita (foto.jpg e foto.png -> foto_cutout.png): il
            // secondo sovrascriverebbe il primo. Resta in lista come errore, fuori dal lotto.
            if (byOutput.TryGetValue(job.OutputPath, out var owner) && !SamePath(owner, file))
            {
                job.Status = JobStatus.Error;
                job.ErrorMessage = QueueTexts.SameOutput(owner);
                job.OutsideBatch = true;
                Jobs.Add(job);
                rejected = true;
                continue;
            }

            batch.AddJob(job);
            Jobs.Add(job);
            Register(job);
        }

        RemoveSuperseded(superseded);

        if (batch.Jobs.Count == 0)
        {
            // Le righe d'errore puntano a questo lotto: il suo numero non si riusa.
            if (rejected) _nextId++;
            return new EnqueueResult(null, superseded);
        }

        _nextId++;
        _batches.Add(batch);
        return new EnqueueResult(batch, superseded);

        void Register(FileJob j)
        {
            if (!byInput.TryGetValue(j.InputPath, out var jobs)) byInput[j.InputPath] = jobs = [];
            jobs.Add(j);
            // Stesso ingresso, stessa uscita: basta il primo. La voce resta valida anche se quel job
            // viene superato, perche' allora se ne accoda uno nuovo con lo stesso ingresso. Uno in
            // Annullamento… non conta: il suo ritaglio non si fara' (foto.jpg saltata, poi foto.png).
            if (j.Status != JobStatus.Cancelling) byOutput.TryAdd(j.OutputPath, j.InputPath);
        }
    }

    // Toglie i job superati con un solo giro della lista e uno per lotto toccato; un lotto in coda
    // rimasto vuoto se ne va.
    private void RemoveSuperseded(List<FileJob> superseded)
    {
        if (superseded.Count == 0) return;
        var set = new HashSet<FileJob>(superseded);
        for (var i = Jobs.Count - 1; i >= 0; i--)
            if (set.Contains(Jobs[i])) Jobs.RemoveAt(i);
        foreach (var old in superseded.Select(j => j.Batch).Distinct())
        {
            old.RemoveJobs(set);
            if (old.State == BatchState.Queued && old.Jobs.Count == 0) _batches.Remove(old);
        }
    }

    public Batch? NextQueued()
    {
        foreach (var b in _batches.Where(b => b.State == BatchState.Queued).ToList())
        {
            if (b.Jobs.Any(j => j.Status == JobStatus.Waiting)) return b;
            // Tutti annullati prima di partire: non c'e' niente da dare al motore.
            b.State = BatchState.Finished;
        }
        return null;
    }

    public IReadOnlyList<string> Start(Batch batch)
    {
        // Gli indici sono quelli del motore: contano solo i job ancora Waiting, nell'ordine.
        // Gli annullati prima del via restano a -1 e non vengono passati.
        var paths = new List<string>();
        var byIndex = new List<FileJob>();
        foreach (var job in batch.Jobs.Where(j => j.Status == JobStatus.Waiting))
        {
            job.Index = paths.Count;
            paths.Add(job.InputPath);
            byIndex.Add(job);
        }
        batch.SetIndexes([.. byIndex]);
        batch.State = BatchState.Loading;
        return paths;
    }

    public void Apply(Batch batch, EngineEvent e)
    {
        switch (e)
        {
            case ModelLoadingEvent:
                batch.State = BatchState.Loading;
                break;
            case StartEvent s:
                batch.Device = s.Device;
                break;
            case ModelReadyEvent:
                batch.State = BatchState.Running;
                break;
            case FileStartEvent fs:
                batch.State = BatchState.Running;
                // Un job in Cancelling resta tale: lo skip e' gia' stato chiesto.
                if (Find(batch, fs.Index) is { } j1 && j1.Status != JobStatus.Cancelling)
                    j1.Status = JobStatus.Running;
                break;
            case ProgressEvent p:
                if (Find(batch, p.Index) is { } j2)
                {
                    // Il cronometro dello stadio riparte solo quando lo stadio cambia: cf manda
                    // molti eventi di refine, e ognuno non deve azzerare il tempo trascorso.
                    if (j2.Stage != p.Stage) j2.StageStartedAt = _now();
                    j2.Stage = p.Stage;
                    j2.StageFraction = p.Fraction;
                    j2.EtaSeconds = p.EtaSeconds;
                    UpdateProgress(j2);
                }
                break;
            case FileDoneEvent d:
                // Done vince anche su Cancelling: il motore ha finito prima di ricevere lo skip.
                if (Find(batch, d.Index) is { } j3)
                {
                    j3.Status = JobStatus.Done;
                    j3.Progress = 1;
                    j3.Elapsed = TimeSpan.FromSeconds(d.Seconds);
                }
                break;
            case FileErrorEvent er:
                if (Find(batch, er.Index) is { } j4)
                {
                    j4.Status = JobStatus.Error;
                    j4.ErrorMessage = er.Message;
                }
                break;
            case FileCancelledEvent c:
                if (Find(batch, c.Index) is { } j5) j5.Status = JobStatus.Cancelled;
                break;
            case DoneEvent:
                batch.State = BatchState.Finished;
                break;
            // FatalEvent e UnreadableLine: nessun effetto qui; per il fatale il chiamante usa FailRemaining.
        }
    }

    /// <summary>
    /// Fa avanzare col tempo la barra dei file in lavorazione: il motore da' una frazione vera
    /// solo dentro cf, e senza questo la barra resterebbe ferma per tutto lo scontorno (su CPU
    /// fino a un minuto, spec §5). Restituisce true se c'e' almeno un file in lavorazione.
    /// </summary>
    public bool Tick()
    {
        var any = false;
        foreach (var job in Jobs.Where(j => j.Status == JobStatus.Running))
        {
            any = true;
            UpdateProgress(job);
        }
        return any;
    }

    // Frazione dello stadio = la maggiore fra quella del motore e quella del tempo trascorso
    // sui secondi misurati (al massimo TimeFractionCap). Mai indietro: uno stadio sconosciuto
    // vale 0 e non deve azzerare la barra.
    private void UpdateProgress(FileJob job)
    {
        if (job.Stage is not { } stage) return;
        var device = job.Batch.Device ?? "cpu";
        var expected = StageProgress.ExpectedSeconds(device, job.Preset, stage);
        var fraction = job.StageFraction;
        if (expected > 0)
        {
            var byTime = Math.Min(TimeFractionCap, (_now() - job.StageStartedAt).TotalSeconds / expected);
            fraction = Math.Max(fraction, byTime);
        }
        var overall = StageProgress.Overall(device, job.Preset, stage, fraction);
        job.Progress = Math.Max(job.Progress, overall);
    }

    /// <summary>
    /// La forma breve di un messaggio per la riga: la prima frase, che regge da sola ("Impossibile avviare
    /// l'elaborazione."). Il dettaglio resta nell'avviso del lotto, che puo' essere chiuso: la riga non
    /// rimanda mai a qualcosa che potrebbe non esserci piu'.
    /// </summary>
    public static string ShortReason(string message)
    {
        var text = message.Trim();
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        if (end >= 0) text = text[..(end + 1)];
        return text.Length > 300 ? text[..299] + "…" : text;
    }

    /// <summary>
    /// Le foto ancora aperte del lotto passano a errore con la forma breve del messaggio (<see cref="ShortReason"/>);
    /// il messaggio completo va sul lotto, cosi' i dettagli non si ripetono su ogni riga.
    /// </summary>
    public void FailRemaining(Batch batch, string message)
    {
        foreach (var job in batch.Jobs.Where(j => j.Status is not (JobStatus.Done or JobStatus.Error or JobStatus.Cancelled)))
        {
            job.Status = JobStatus.Error;
            job.ErrorMessage = ShortReason(message);
        }
        batch.ErrorMessage = message;
        batch.State = BatchState.Finished;
    }

    public TimeSpan? EstimateRemaining()
    {
        // Un solo giro della lista: media dei tempi delle foto finite per quelle rimaste.
        int done = 0, left = 0;
        var seconds = 0.0;
        foreach (var j in Jobs)
        {
            if (j.Status == JobStatus.Done && j.Elapsed is { } elapsed) { done++; seconds += elapsed.TotalSeconds; }
            else if (j.Status is JobStatus.Waiting or JobStatus.Running or JobStatus.Cancelling) left++;
        }
        if (done == 0) return null;
        return TimeSpan.FromSeconds(seconds / done * left);
    }

    // Indici non trovati (job superati e tolti dal lotto): l'evento si ignora.
    private static FileJob? Find(Batch batch, int index) => batch.JobAt(index);
}
