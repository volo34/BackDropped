using Xunit;

namespace BackDropped.Core.Tests;

public class QueueTextsTests
{
    [Theory]
    [InlineData(1, "Sfondo rimosso da 1 foto")]
    [InlineData(3, "Sfondo rimosso da 3 foto")]
    public void FinishedTitle_SaysTheResult(int done, string expected) =>
        Assert.Equal(expected, QueueTexts.FinishedTitle(done));

    [Fact]
    public void CountdownMessage_SaysWhereTheFilesAreAndWhatHappensNext() =>
        Assert.Equal(
            "Le immagini sono nella cartella degli originali. Chiusura tra 5 secondi.",
            QueueTexts.CountdownMessage(0, 5));

    [Fact]
    public void FinishedMessage_WithoutCountdown_SaysWhereTheFilesAre()
    {
        Assert.Equal("Le immagini sono nella cartella degli originali.", QueueTexts.FinishedMessage(0));
        Assert.Equal("2 foto annullate. Le immagini sono nella cartella degli originali.", QueueTexts.FinishedMessage(2));
        Assert.DoesNotContain("Chiusura", QueueTexts.FinishedMessage(1));
    }

    [Fact]
    public void CountdownMessage_SingularSecondAndCancelledPhotos()
    {
        Assert.EndsWith("Chiusura tra 1 secondo.", QueueTexts.CountdownMessage(0, 1));
        Assert.StartsWith("1 foto annullata. Le immagini", QueueTexts.CountdownMessage(1, 3));
        Assert.StartsWith("2 foto annullate. Le immagini", QueueTexts.CountdownMessage(2, 3));
    }

    [Theory]
    [InlineData(1, "1 foto non riuscita", "Le altre 2 sono pronte.", 2)]
    [InlineData(3, "3 foto non riuscite", "", 0)]
    [InlineData(2, "2 foto non riuscite", "L'altra è pronta.", 1)]
    public void FailedTexts(int failed, string title, string message, int done)
    {
        Assert.Equal(title, QueueTexts.FailedTitle(failed));
        Assert.Equal(message, QueueTexts.FailedMessage(done));
    }
}
