using static BackDropped.Core.Lang;

namespace BackDropped.Core;

/// <summary>
/// Un modello del selettore: la chiave del motore, il nome breve, la riga di qualità/tempi (dal
/// catalogo) e se ha il badge «Consigliato». File a parte da ModelCatalog.cs, che compila anche
/// l'estensione del menu (senza ModelTexts).
/// </summary>
public sealed record ModelChoice(string Key, string Name, string Detail, bool Recommended = false)
{
    /// <summary>«(predefinito per Alta)» accanto al nome; vuoto se il modello non e' predefinito di nessuna qualita'.</summary>
    public string DefaultNote => ModelTexts.DefaultNote(Key);

    public bool IsDefault => DefaultNote.Length > 0;

    // Il menu delle qualita' ha un modello di voce (nome, nota del predefinito, badge): il lettore di schermo legge questo.
    public override string ToString() =>
        (IsDefault ? $"{Name} {DefaultNote}" : Name) + (Recommended ? T(", consigliato", ", recommended") : "");
}
