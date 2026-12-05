using static BackDropped.Core.Lang;

namespace BackDropped.Core;

/// <summary>
/// I testi della coda scritti in frasi: numeri e singolari/plurali in un posto solo, testabili senza la UI
/// (tono e glossario in docs/FASE-3-MENU-CONTESTUALE.md, "Testi").
/// </summary>
public static class QueueTexts
{
    private static string Photos(int n) => n == 1 ? T("1 foto", "1 photo") : T($"{n} foto", $"{n} photos");

    /// <summary>Riga non accodata: un'altra foto viva scrive lo stesso file d'uscita. "Stesso file d'uscita di foto.jpg."</summary>
    public static string SameOutput(string otherInputPath) =>
        T($"Stesso file d'uscita di {Path.GetFileName(otherInputPath)}.", $"Same output file as {Path.GetFileName(otherInputPath)}.");

    /// <summary>Titolo di fine coda: dice il risultato. "Sfondo rimosso da 3 foto".</summary>
    public static string FinishedTitle(int done) => T($"Sfondo rimosso da {Photos(done)}", $"Background removed from {Photos(done)}");

    /// <summary>Le foto annullate, se ce ne sono, in apertura del messaggio: "1 foto annullata." / "2 foto annullate.". Altrimenti vuoto.</summary>
    public static string CancelledNote(int cancelled) => cancelled switch
    {
        <= 0 => "",
        1 => T("1 foto annullata.", "1 photo canceled."),
        _ => T($"{cancelled} foto annullate.", $"{cancelled} photos canceled."),
    };

    /// <summary>Messaggio di fine coda senza chiusura automatica (download ancora in corso): dove sono i file.</summary>
    public static string FinishedMessage(int cancelled)
    {
        var note = CancelledNote(cancelled);
        return (note.Length == 0 ? "" : note + " ") + T("Le immagini sono nella cartella degli originali.", "The images are in the same folder as the originals.");
    }

    /// <summary>Messaggio del conto alla rovescia: dove sono i file e cosa sta per succedere.</summary>
    public static string CountdownMessage(int cancelled, int secondsLeft)
    {
        var seconds = secondsLeft == 1 ? T("1 secondo", "1 second") : T($"{secondsLeft} secondi", $"{secondsLeft} seconds");
        return T($"{FinishedMessage(cancelled)} Chiusura tra {seconds}.", $"{FinishedMessage(cancelled)} Closing in {seconds}.");
    }

    /// <summary>Titolo dell'avviso di fine coda con errori sulle foto: "1 foto non riuscita" / "2 foto non riuscite".</summary>
    public static string FailedTitle(int failed) =>
        failed == 1 ? T("1 foto non riuscita", "1 photo failed") : T($"{failed} foto non riuscite", $"{failed} photos failed");

    /// <summary>Messaggio dell'avviso di fine coda con errori: conta le foto pronte (nessun messaggio se non ce ne sono).</summary>
    public static string FailedMessage(int done) => done switch
    {
        <= 0 => "",
        1 => T("L'altra è pronta.", "The other one is ready."),
        _ => T($"Le altre {done} sono pronte.", $"The other {done} are ready."),
    };
}
