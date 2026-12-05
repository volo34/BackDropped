using System.Text;

namespace BackDropped.Core.Tests;

public class CommandLineTests
{
    [Fact]
    public void IsBareLaunch_OnlyWithoutArguments()
    {
        // Un lancio senza argomenti apre la finestra (la pagina Impostazioni lo rende sensato);
        // con argomenti sbagliati l'errore resta.
        Assert.True(CommandLine.IsBareLaunch([]));
        Assert.False(CommandLine.IsBareLaunch(["--preset", "normale"]));
        Assert.False(CommandLine.IsBareLaunch(["C:\a.jpg"]));
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["C:\a.jpg"]));
    }

    [Fact]
    public void Parse_PresetAndFiles()
    {
        var r = CommandLine.Parse(["--preset", "normale", "C:\\a.jpg", "C:\\b.png"]);
        Assert.Equal("normale", r.Preset);
        Assert.Equal(["C:\\a.jpg", "C:\\b.png"], r.Files);
    }

    [Fact]
    public void Parse_InputFiles()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "C:\\x\\a.jpg\r\n\r\nC:\\x\\b.jpg\r\n", new UTF8Encoding(true));
            var r = CommandLine.Parse(["--preset", "veloce", "--input-files", path]);
            Assert.Equal(["C:\\x\\a.jpg", "C:\\x\\b.jpg"], r.Files);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Parse_InputFiles_KeepsApostropheAccentsAndSpaces(bool bom)
    {
        // L'elenco e' UTF-8 (spec §4.2), con o senza BOM: i nomi veri hanno apostrofi, accenti e spazi.
        string[] files =
        [
            "C:\\Utenti\\Nome D'Esempio\\foto d'estate è.jpg",
            "C:\\Utenti\\Nome D'Esempio\\città nuova\\perché ü ñ.png",
        ];
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, string.Join("\r\n", files) + "\r\n", new UTF8Encoding(bom));
            var r = CommandLine.Parse(["--preset", "normale", "--input-files", path]);
            Assert.Equal(files, r.Files);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Parse_RemovesDuplicatesCaseInsensitive()
    {
        var r = CommandLine.Parse(["--preset", "massima", "C:\\A.jpg", "c:\\a.JPG"]);
        Assert.Equal(["C:\\A.jpg"], r.Files);
    }

    [Fact]
    public void Parse_RejectsUnknownPreset()
    {
        var ex = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["--preset", "rapido", "C:\\a.jpg"]));
        Assert.Contains("rapido", ex.Message);
    }

    [Fact]
    public void Parse_RejectsMissingPreset()
    {
        var ex = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["foto.jpg"]));
        Assert.Equal("Manca --preset. Valori ammessi: veloce (Bassa), normale (Media), massima (Alta).", ex.Message);
    }

    [Fact]
    public void Parse_Messages_UseWindowsVocabulary()
    {
        Assert.Equal("Opzione non riconosciuta: --boh.",
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["--boh"])).Message);
        Assert.StartsWith("Valore di --preset non valido: \"rapido\". Valori ammessi: veloce (Bassa)",
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["--preset", "rapido", "foto.jpg"])).Message);
        Assert.StartsWith("Nessuna foto da elaborare.",
            Assert.Throws<CommandLineException>(() => CommandLine.Parse(["--preset", "veloce"])).Message);
    }

    [Fact]
    public void Parse_RejectsNoFiles() =>
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(["--preset", "veloce"]));

    [Fact]
    public void Split_KeepsApostropheAccentsAndSpaces()
    {
        var t = CommandLine.Split("\"C:\\Users\\Niccolò D'Angelo\\foto d'estate è.jpg\" --preset veloce");
        Assert.Equal(["C:\\Users\\Niccolò D'Angelo\\foto d'estate è.jpg", "--preset", "veloce"], t);
    }

    [Fact]
    public void StripExecutable_DropsOwnExe()
    {
        var exe = Environment.ProcessPath!;
        Assert.Equal(["--preset", "veloce"], CommandLine.StripExecutable([exe, "--preset", "veloce"]));
        Assert.Equal(["--preset", "veloce"], CommandLine.StripExecutable(["--preset", "veloce"]));
    }

    [Fact]
    public void StripExecutable_DropsOwnExeWrittenWithoutExtension()
    {
        // Da cmd si puo' lanciare "...\BackDropped --preset ..." e la riga reindirizzata
        // conserva il token cosi' come e' stato scritto (verificato a mano in Task 8).
        var exe = Environment.ProcessPath!;
        Assert.Equal(["--preset", "veloce"],
            CommandLine.StripExecutable([Path.ChangeExtension(exe, null), "--preset", "veloce"]));
        Assert.Equal(["--preset", "veloce"],
            CommandLine.StripExecutable([Path.GetFileNameWithoutExtension(exe), "--preset", "veloce"]));
    }
}
