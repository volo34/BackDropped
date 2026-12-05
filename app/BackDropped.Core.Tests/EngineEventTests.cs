using BackDropped.Core;

namespace BackDropped.Core.Tests;

public class EngineEventTests
{
    [Fact]
    public void Parse_Progress()
    {
        var e = EngineEvent.Parse("{\"event\":\"progress\",\"index\":2,\"stage\":\"refine\",\"fraction\":0.25,\"eta_s\":40.5}");
        Assert.Equal(new ProgressEvent(2, "refine", 0.25, 40.5), e);

        var n = (ProgressEvent)EngineEvent.Parse("{\"event\":\"progress\",\"index\":2,\"stage\":\"refine\",\"fraction\":0.25,\"eta_s\":null}");
        Assert.Null(n.EtaSeconds);
    }

    [Fact]
    public void Parse_FileDone_EscapedPath()
    {
        // Il motore scrive ASCII: la e accentata arriva come \u00e8.
        var e = (FileDoneEvent)EngineEvent.Parse("{\"event\":\"file_done\",\"index\":0,\"path\":\"a\",\"output\":\"C:\\\\Foto\\\\l\\u00e8'x_cutout.png\",\"seconds\":1.5,\"stages\":{}}");
        Assert.Contains("\u00e8", e.Output);
        Assert.Contains("'", e.Output);
        Assert.Equal(1.5, e.Seconds);
    }

    [Fact]
    public void Parse_Start()
    {
        var e = (StartEvent)EngineEvent.Parse("{\"event\":\"start\",\"files\":1,\"preset\":\"normale\",\"model\":\"m\",\"device\":\"cpu\",\"backend\":\"onnx\"}");
        Assert.Equal(new StartEvent("normale", "m", "cpu", "onnx"), e);
    }

    [Fact]
    public void Parse_Fatal() =>
        Assert.Equal(new FatalEvent("boom"), EngineEvent.Parse("{\"event\":\"fatal\",\"message\":\"boom\"}"));

    [Fact]
    public void Parse_Done() =>
        Assert.Equal(new DoneEvent(3, 1, 2, 9.5),
            EngineEvent.Parse("{\"event\":\"done\",\"ok\":3,\"failed\":1,\"cancelled\":2,\"seconds\":9.5}"));

    [Theory]
    [InlineData("{\"event\":\"progr")]
    [InlineData("\"ciao\"")]
    [InlineData("{\"event\":\"nuovo_evento\"}")]
    [InlineData("{\"event\":\"progress\",\"index\":\"x\"}")]
    [InlineData("")]
    public void Parse_NotJson_ReturnsUnreadable(string line) =>
        Assert.Equal(new UnreadableLine(line), EngineEvent.Parse(line));
    // ---- gestione dei modelli (Fase 2e, spec §2) ----

    [Fact]
    public void Parse_Model()
    {
        Assert.Equal(new ModelStatusEvent("birefnet_lite", true, 177_000_000, "aa62cd87eafb9cc43056d08ef3615a14628b831d"),
            EngineEvent.Parse("{\"event\":\"model\",\"key\":\"birefnet_lite\",\"installed\":true,\"size_bytes\":177000000,\"revision\":\"aa62cd87eafb9cc43056d08ef3615a14628b831d\"}"));
        var n = (ModelStatusEvent)EngineEvent.Parse("{\"event\":\"model\",\"key\":\"ben2\",\"installed\":false,\"size_bytes\":0}");
        Assert.False(n.Installed);
        Assert.Null(n.Revision);
    }

    [Fact]
    public void Parse_Download()
    {
        Assert.Equal(new DownloadStartEvent("ben2", 1_190_000_000),
            EngineEvent.Parse("{\"event\":\"download_start\",\"key\":\"ben2\",\"total_bytes\":1190000000}"));
        Assert.Equal(new DownloadProgressEvent("ben2", 5_000_000_000, 6_000_000_000),
            EngineEvent.Parse("{\"event\":\"download_progress\",\"key\":\"ben2\",\"done_bytes\":5000000000,\"total_bytes\":6000000000}"));
        Assert.Equal(new DownloadDoneEvent("ben2", 1_190_000_000),
            EngineEvent.Parse("{\"event\":\"download_done\",\"key\":\"ben2\",\"size_bytes\":1190000000}"));
        Assert.Equal(new DownloadDoneEvent("ben2", 1, true),
            EngineEvent.Parse("{\"event\":\"download_done\",\"key\":\"ben2\",\"size_bytes\":1,\"already_present\":true}"));
        Assert.Equal(new DownloadDoneEvent("ben2", 1, false),
            EngineEvent.Parse("{\"event\":\"download_done\",\"key\":\"ben2\",\"size_bytes\":1,\"already_present\":false}"));
        Assert.Equal(new DownloadCancelledEvent("ben2"),
            EngineEvent.Parse("{\"event\":\"download_cancelled\",\"key\":\"ben2\"}"));
        // Dimensione totale non ancora nota.
        Assert.Null(((DownloadStartEvent)EngineEvent.Parse("{\"event\":\"download_start\",\"key\":\"ben2\",\"total_bytes\":null}")).TotalBytes);
    }

    [Fact]
    public void Parse_Removed() =>
        Assert.Equal(new ModelRemovedEvent("ben2", 1_190_000_000),
            EngineEvent.Parse("{\"event\":\"removed\",\"key\":\"ben2\",\"freed_bytes\":1190000000}"));

    [Fact]
    public void Parse_DoneOfACommand_HasNoCounts()
    {
        Assert.Equal(new CommandDoneEvent(), EngineEvent.Parse("{\"event\":\"done\"}"));
        // Un done di lotto con un campo mancante resta illeggibile, come prima.
        Assert.IsType<UnreadableLine>(EngineEvent.Parse("{\"event\":\"done\",\"ok\":3}"));
    }

    [Theory]
    [InlineData("{\"event\":\"model\",\"installed\":true}")]
    [InlineData("{\"event\":\"download_progress\",\"key\":\"ben2\",\"done_bytes\":\"x\"}")]
    public void Parse_ModelEventsWithBadFields_AreUnreadable(string line) =>
        Assert.IsType<UnreadableLine>(EngineEvent.Parse(line));
}
