using System.Text;
using FirmaCatalogo;

namespace BackDropped.Core.Tests;

/// <summary>Lo strumento di firma (I1, I2, I4 della review): sempre con percorsi espliciti in una cartella temporanea.</summary>
public sealed class FirmaCatalogoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rb-firma-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public FirmaCatalogoTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private string Private => Path.Combine(_dir, "chiavi", "privata.pem");
    private string Public => Path.Combine(_dir, "pubblica.pem");
    private string CatalogFile => Path.Combine(_dir, "catalogo.json");

    private int Run(params string[] args) => Tool.Run(args, _out, _err);

    private int Generate(params string[] extra) => Run(["genera-chiavi", "--privata", Private, "--pubblica", Public, .. extra]);

    private int Sign(string json)
    {
        File.WriteAllBytes(CatalogFile, new UTF8Encoding(false).GetBytes(json.ReplaceLineEndings("\n")));
        return Run("firma", CatalogFile, "--privata", Private, "--pubblica", Public);
    }

    [Fact]
    public void GenerateThenSignThenVerify()
    {
        Assert.Equal(0, Generate());
        Assert.Equal(0, Sign(TestCatalog.Json(number: 1)));
        Assert.Equal(0, Run("verifica", CatalogFile, "--pubblica", Public));
        Assert.True(CatalogSignature.Verify(File.ReadAllBytes(CatalogFile), File.ReadAllText(CatalogFile + ".sig"), File.ReadAllText(Public)));
    }

    [Fact]
    public void Generate_RefusesWhenThePublicKeyExists()
    {
        File.WriteAllText(Public, "vecchia");
        Assert.Equal(1, Generate());
        Assert.Contains("--ruota-chiave", _err.ToString());
        Assert.Equal("vecchia", File.ReadAllText(Public));
        Assert.False(File.Exists(Private));
    }

    [Fact]
    public void Generate_RefusesWhenThePrivateKeyExists()
    {
        Assert.Equal(0, Generate());
        File.Delete(Public);
        var before = File.ReadAllText(Private);
        Assert.Equal(1, Generate());
        Assert.Equal(before, File.ReadAllText(Private));
    }

    [Fact]
    public void Rotate_WarnsAndBacksUpThePrivateKey()
    {
        Assert.Equal(0, Generate());
        var before = File.ReadAllText(Private);
        Assert.Equal(0, Generate("--ruota-chiave"));
        Assert.Contains("ATTENZIONE", _err.ToString());
        var backup = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Private)!, "privata.pem.bak-*"));
        Assert.Equal(before, File.ReadAllText(backup));
        Assert.NotEqual(before, File.ReadAllText(Private));
    }

    [Fact]
    public void Generate_RefusesAPrivateKeyInsideAGitFolder()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "repo", ".git"));
        var r = Run("genera-chiavi", "--privata", Path.Combine(_dir, "repo", "k-privata.pem"), "--pubblica", Public);
        Assert.Equal(1, r);
        Assert.False(File.Exists(Path.Combine(_dir, "repo", "k-privata.pem")));
    }

    [Fact]
    public void Sign_WithoutPrivateKey_SaysToCopyIt_NotToGenerateANewOne()
    {
        var r = Sign(TestCatalog.Json());
        Assert.Equal(1, r);
        Assert.Contains("Copiala", _err.ToString());
        Assert.Contains("solo la prima volta", _err.ToString());
    }

    [Fact]
    public void Sign_RefusesCarriageReturns()
    {
        Assert.Equal(0, Generate());
        File.WriteAllText(CatalogFile, TestCatalog.Json().ReplaceLineEndings("\r\n"));
        Assert.Equal(1, Run("firma", CatalogFile, "--privata", Private, "--pubblica", Public));
        Assert.Contains("CR", _err.ToString());
        Assert.False(File.Exists(CatalogFile + ".sig"));
    }

    [Fact]
    public void Sign_RefusesANumberNotHigherThanTheLastSigned()
    {
        Assert.Equal(0, Generate());
        Assert.Equal(0, Sign(TestCatalog.Json(number: 2)));
        // Stessi byte: rifirmare va bene.
        Assert.Equal(0, Sign(TestCatalog.Json(number: 2)));
        // Stesso numero, contenuto diverso: no.
        Assert.Equal(1, Sign(TestCatalog.Json("2026-11-30", number: 2)));
        // Numero piu' piccolo: no.
        Assert.Equal(1, Sign(TestCatalog.Json(number: 1)));
        // Numero piu' grande: si'.
        Assert.Equal(0, Sign(TestCatalog.Json("2026-11-30", number: 3)));
    }

    [Fact]
    public void Sign_RefusesAFutureDateAndAMissingNumber()
    {
        Assert.Equal(0, Generate());
        Assert.Equal(1, Sign(TestCatalog.Json("2207-01-01", number: 1)));
        Assert.Contains("futuro", _err.ToString());
        Assert.Equal(1, Sign(TestCatalog.Json(number: 0)));
        Assert.Contains("numero", _err.ToString());
    }

    [Fact]
    public void Sign_RefusesWhenThePrivateKeyDoesNotMatchThePublicOne()
    {
        Assert.Equal(0, Generate());
        File.WriteAllText(Public, CatalogSignature.GenerateKeys().PublicPem);
        Assert.Equal(1, Sign(TestCatalog.Json()));
        Assert.Contains("non corrisponde", _err.ToString());
    }
}
