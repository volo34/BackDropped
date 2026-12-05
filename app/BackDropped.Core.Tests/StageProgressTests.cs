using BackDropped.Core;

namespace BackDropped.Core.Tests;

public class StageProgressTests
{
    public static IEnumerable<object[]> Combos() =>
        from d in new[] { "cpu", "cuda" } from p in new[] { "veloce", "normale", "massima" } select new object[] { d, p };

    [Theory, MemberData(nameof(Combos))]
    public void Overall_Bounds(string d, string p)
    {
        Assert.Equal(0, StageProgress.Overall(d, p, "load", 0), 1e-9);
        Assert.Equal(1, StageProgress.Overall(d, p, "save", 1), 1e-9);
    }

    [Theory, MemberData(nameof(Combos))]
    public void Overall_Monotonic(string d, string p)
    {
        var prev = -1.0;
        foreach (var s in StageProgress.Stages)
            foreach (var f in new[] { 0, 0.5, 1 })
            {
                var v = StageProgress.Overall(d, p, s, f);
                Assert.True(v >= prev - 1e-12, $"{d}/{p}/{s}/{f}");
                prev = v;
            }
    }

    [Fact]
    public void Overall_UnknownInputs_StayInRange()
    {
        Assert.InRange(StageProgress.Overall("tpu", "boh", "strano", 0.5), 0, 1);
        Assert.InRange(StageProgress.Overall("cpu", "normale", "save", 7), 0, 1);
        Assert.InRange(StageProgress.Overall("cpu", "normale", "load", -3), 0, 1);
    }

    [Fact]
    public void Label_KnownAndUnknown()
    {
        Assert.Equal("Apertura", StageProgress.Label("load"));
        Assert.Equal("Rimozione sfondo", StageProgress.Label("inference"));
        Assert.Equal("Rifinitura bordi", StageProgress.Label("refine"));
        Assert.Equal("Correzione colori", StageProgress.Label("foreground"));
        Assert.Equal("Salvataggio", StageProgress.Label("save"));
        Assert.Equal("altro", StageProgress.Label("altro"));
    }

    [Fact]
    public void ExpectedSeconds_MeasuredValues_WithOverallFallbacks()
    {
        Assert.Equal(16.63, StageProgress.ExpectedSeconds("cpu", "veloce", "inference"), 1e-9);
        Assert.Equal(4.348, StageProgress.ExpectedSeconds("cuda", "massima", "refine"), 1e-9);
        // Device e preset sconosciuti: come Overall, cpu/normale.
        Assert.Equal(53.408, StageProgress.ExpectedSeconds("tpu", "boh", "inference"), 1e-9);
        // Stadio sconosciuto: nessuna durata attesa.
        Assert.Equal(0, StageProgress.ExpectedSeconds("cpu", "normale", "strano"));
    }
}
