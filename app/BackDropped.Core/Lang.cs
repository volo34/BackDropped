// Compilato anche nell'estensione del menu (net48): solo API presenti in entrambi.
using System;
using System.Globalization;
using System.Threading;

namespace BackDropped.Core;

/// <summary>
/// La lingua dei testi: italiano se la lingua dell'interfaccia di Windows e' l'italiano (it-IT, it-CH...),
/// inglese in tutti gli altri casi. Si decide al primo testo chiesto e resta fissa per la sessione.
/// Ogni testo visibile e' scritto nel punto in cui si usa come <c>T("italiano", "english")</c>: un solo
/// meccanismo per il Core (net10), l'app WinUI (anche lo XAML, tramite <c>UiTexts</c>) e
/// l'estensione del menu (net48, che compila questo stesso file).
/// La variabile d'ambiente <see cref="OverrideVariable"/> (it o en) forza la lingua: serve per provare
/// l'app nell'altra lingua senza cambiare quella di Windows. I test la fissano con <see cref="SetDefault"/>
/// o, per un solo test, con <see cref="Use"/>.
/// </summary>
public static class Lang
{
    /// <summary>
    /// BACKDROPPED_LANG=en (o it): forza la lingua dell'app. E' la stessa variabile del motore
    /// (removebg	esti.py); l'app la imposta sempre nei processi del motore (<see cref="ApplyTo"/>).
    /// </summary>
    public const string OverrideVariable = "BACKDROPPED_LANG";

    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it-IT");
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    private static readonly object Gate = new();
    private static bool? _default;
    // Per un test: vale solo nel flusso che l'ha impostata (e nei thread e task che parte), senza toccare gli altri test.
    private static readonly AsyncLocal<bool?> Forced = new();

    /// <summary>Vero se i testi sono in italiano.</summary>
    public static bool IsItalian
    {
        get
        {
            if (Forced.Value is { } forced) return forced;
            lock (Gate) return _default ??= Detect(Environment.GetEnvironmentVariable(OverrideVariable), CultureInfo.CurrentUICulture);
        }
    }

    /// <summary>Il testo nella lingua della sessione.</summary>
    public static string T(string italian, string english) => IsItalian ? italian : english;

    /// <summary>Numeri e date: it-IT in italiano, en-US in inglese.</summary>
    public static CultureInfo Culture => IsItalian ? Italian : English;

    /// <summary>Il codice della lingua per Windows (PrimaryLanguageOverride): «it-IT» o «en-US».</summary>
    public static string Tag => Culture.Name;

    /// <summary>Il codice a due lettere: «it» o «en» (catalogo, motore).</summary>
    public static string Code => IsItalian ? "it" : "en";

    /// <summary>
    /// Passa la lingua dell'app a un processo del motore: <see cref="OverrideVariable"/> vale sempre
    /// <see cref="Code"/>, cosi' app e motore non possono parlare due lingue diverse.
    /// </summary>
    public static void ApplyTo(System.Collections.Generic.IDictionary<string, string?> environment) =>
        environment[OverrideVariable] = Code;

    /// <summary>
    /// La scelta, pura: la variabile d'ambiente se vale «it» o «en» (anche «it-IT», «en_US»: come il
    /// motore), altrimenti la lingua dell'interfaccia (italiano per ogni it-*, inglese per tutto il resto).
    /// </summary>
    public static bool Detect(string? overrideValue, CultureInfo uiCulture)
    {
        switch (overrideValue?.Trim().ToLowerInvariant().Replace('-', '_').Split('.')[0].Split('_')[0])
        {
            case "it": return true;
            case "en": return false;
        }
        return IsItalianCulture(uiCulture);
    }

    public static bool IsItalianCulture(CultureInfo culture) =>
        string.Equals(culture.TwoLetterISOLanguageName, "it", StringComparison.OrdinalIgnoreCase);

    /// <summary>Fissa la lingua per tutto il processo (i test, prima di tutto il resto).</summary>
    public static void SetDefault(bool italian)
    {
        lock (Gate) _default = italian;
    }

    /// <summary>Forza la lingua nel flusso corrente fino al Dispose (un test alla volta, senza toccare gli altri).</summary>
    public static IDisposable Use(bool italian)
    {
        var previous = Forced.Value;
        Forced.Value = italian;
        return new Restore(previous);
    }

    private sealed class Restore(bool? previous) : IDisposable
    {
        public void Dispose() => Forced.Value = previous;
    }
}
