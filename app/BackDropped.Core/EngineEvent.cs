using System.Text.Json;

namespace BackDropped.Core;

/// <summary>Un evento del motore: una riga JSON su stdout (contratto in removebg/__main__.py).</summary>
public abstract record EngineEvent
{
    /// <summary>
    /// Legge una riga. Non lancia mai: una riga non JSON, non oggetto, con evento
    /// sconosciuto o con campi mancanti/di tipo sbagliato diventa <see cref="UnreadableLine"/>,
    /// cosi' un motore piu' nuovo dell'app non puo' far cadere la lettura del lotto.
    /// </summary>
    public static EngineEvent Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("event", out var ev)
                || ev.ValueKind != JsonValueKind.String)
                return new UnreadableLine(line);

            return ev.GetString() switch
            {
                "start" => new StartEvent(Str(r, "preset"), Str(r, "model"), Str(r, "device"), OptStr(r, "backend")),
                "model_loading" => new ModelLoadingEvent(),
                "model_ready" => new ModelReadyEvent(Num(r, "seconds")),
                "file_start" => new FileStartEvent(Int(r, "index"), Str(r, "path")),
                "progress" => new ProgressEvent(Int(r, "index"), Str(r, "stage"), Num(r, "fraction"), OptNum(r, "eta_s")),
                "file_done" => new FileDoneEvent(Int(r, "index"), Str(r, "output"), Num(r, "seconds")),
                "file_error" => new FileErrorEvent(Int(r, "index"), Str(r, "message")),
                "file_cancelled" => new FileCancelledEvent(Int(r, "index")),
                // Il done dei comandi di gestione dei modelli non ha conteggi: e' un altro evento.
                "done" when !(r.TryGetProperty("ok", out _) || r.TryGetProperty("failed", out _)
                    || r.TryGetProperty("cancelled", out _) || r.TryGetProperty("seconds", out _)) => new CommandDoneEvent(),
                "done" => new DoneEvent(Int(r, "ok"), Int(r, "failed"), Int(r, "cancelled"), Num(r, "seconds")),
                "model" => new ModelStatusEvent(Str(r, "key"), Get(r, "installed").GetBoolean(), OptLong(r, "size_bytes") ?? 0, OptStr(r, "revision")),
                "download_start" => new DownloadStartEvent(Str(r, "key"), OptLong(r, "total_bytes")),
                "download_progress" => new DownloadProgressEvent(Str(r, "key"), Long(r, "done_bytes"), OptLong(r, "total_bytes")),
                "download_done" => new DownloadDoneEvent(Str(r, "key"), OptLong(r, "size_bytes") ?? 0, OptBool(r, "already_present")),
                "download_cancelled" => new DownloadCancelledEvent(Str(r, "key")),
                "removed" => new ModelRemovedEvent(Str(r, "key"), OptLong(r, "freed_bytes") ?? 0),
                "fatal" => new FatalEvent(Str(r, "message")),
                _ => new UnreadableLine(line),
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException
            or OverflowException)
        {
            return new UnreadableLine(line);
        }
    }

    // I campi obbligatori mancanti lanciano KeyNotFoundException (intercettata sopra).
    private static JsonElement Get(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) ? v : throw new KeyNotFoundException(name);

    private static string Str(JsonElement r, string name) => Get(r, name).GetString() ?? throw new FormatException(name);
    private static int Int(JsonElement r, string name) => Get(r, name).GetInt32();
    private static double Num(JsonElement r, string name) => Get(r, name).GetDouble();
    private static long Long(JsonElement r, string name) => checked((long)Get(r, name).GetDouble());

    // I byte possono superare int; null o assente = non noto.
    private static long? OptLong(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? checked((long)v.GetDouble()) : null;

    private static string? OptStr(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? OptBool(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static double? OptNum(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}

public sealed record StartEvent(string Preset, string Model, string Device, string? Backend) : EngineEvent;
public sealed record ModelLoadingEvent() : EngineEvent;
public sealed record ModelReadyEvent(double Seconds) : EngineEvent;
public sealed record FileStartEvent(int Index, string Path) : EngineEvent;
public sealed record ProgressEvent(int Index, string Stage, double Fraction, double? EtaSeconds) : EngineEvent;
public sealed record FileDoneEvent(int Index, string Output, double Seconds) : EngineEvent;
public sealed record FileErrorEvent(int Index, string Message) : EngineEvent;
public sealed record FileCancelledEvent(int Index) : EngineEvent;
public sealed record DoneEvent(int Ok, int Failed, int Cancelled, double Seconds) : EngineEvent;
public sealed record FatalEvent(string Message) : EngineEvent;
public sealed record UnreadableLine(string Raw) : EngineEvent;

// ---- gestione dei modelli (Fase 2e, spec §2: comandi modelli, scarica, rimuovi) ----

/// <summary>Il «done» di un comando di gestione: senza conteggi, a differenza di quello del lotto.</summary>
public sealed record CommandDoneEvent() : EngineEvent;
public sealed record ModelStatusEvent(string Key, bool Installed, long SizeBytes, string? Revision) : EngineEvent;
public sealed record DownloadStartEvent(string Key, long? TotalBytes) : EngineEvent;
public sealed record DownloadProgressEvent(string Key, long DoneBytes, long? TotalBytes) : EngineEvent;
/// <summary>AlreadyPresent: la revisione era gia' completa nella cache e il motore non ha scaricato niente
/// (null = il motore non lo dice).</summary>
public sealed record DownloadDoneEvent(string Key, long SizeBytes, bool? AlreadyPresent = null) : EngineEvent;
public sealed record DownloadCancelledEvent(string Key) : EngineEvent;
public sealed record ModelRemovedEvent(string Key, long FreedBytes) : EngineEvent;
