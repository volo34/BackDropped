using System.Security.Cryptography;
using System.Text;

namespace BackDropped.Core.Tests;

public sealed class CatalogSignatureTests
{
    private static readonly (string Private, string Public) Keys = CatalogSignature.GenerateKeys();
    private static readonly byte[] Data = Encoding.UTF8.GetBytes(TestCatalog.Json());

    [Fact]
    public void GeneratedKeys_ArePemP256()
    {
        Assert.StartsWith("-----BEGIN PRIVATE KEY-----", Keys.Private);
        Assert.StartsWith("-----BEGIN PUBLIC KEY-----", Keys.Public);
        using var k = ECDsa.Create();
        k.ImportFromPem(Keys.Public);
        Assert.Equal(256, k.KeySize);
    }

    [Fact]
    public void SignThenVerify_IsValid()
    {
        var sig = CatalogSignature.Sign(Data, Keys.Private);
        Assert.True(CatalogSignature.Verify(Data, sig, Keys.Public));
        // Con a capo e spazi intorno (un editor che aggiunge l'a capo finale) vale lo stesso.
        Assert.True(CatalogSignature.Verify(Data, "\n " + sig + "\r\n", Keys.Public));
    }

    [Fact]
    public void Signature_IsDerInBase64_LikeOpenSsl()
    {
        // openssl dgst -sha256 -sign produce DER: chi vuole puo' verificare anche senza lo strumento.
        var der = Convert.FromBase64String(CatalogSignature.Sign(Data, Keys.Private));
        using var k = ECDsa.Create();
        k.ImportFromPem(Keys.Public);
        Assert.True(k.VerifyData(Data, der, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }

    [Fact]
    public void ChangedContent_IsNotValid()
    {
        var sig = CatalogSignature.Sign(Data, Keys.Private);
        var changed = Encoding.UTF8.GetBytes(TestCatalog.Json().Replace("ZhengPeng7/BiRefNet_lite", "Attacker/BiRefNet_lite"));
        Assert.False(CatalogSignature.Verify(changed, sig, Keys.Public));
    }

    [Fact]
    public void OtherKey_IsNotValid()
    {
        var other = CatalogSignature.GenerateKeys();
        var sig = CatalogSignature.Sign(Data, other.PrivatePem);
        Assert.False(CatalogSignature.Verify(Data, sig, Keys.Public));
    }

    [Theory]
    [InlineData("")]
    [InlineData("non base64 !!!")]
    [InlineData("AAAA")]
    public void GarbageSignature_IsNotValid_NeverThrows(string sig)
    {
        Assert.False(CatalogSignature.Verify(Data, sig, Keys.Public));
    }

    [Fact]
    public void BrokenOrWrongPublicKey_IsNotValid_NeverThrows()
    {
        var sig = CatalogSignature.Sign(Data, Keys.Private);
        Assert.False(CatalogSignature.Verify(Data, sig, "non una chiave"));
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.False(CatalogSignature.Verify(Data, sig, p384.ExportSubjectPublicKeyInfoPem()));
        using var rsa = RSA.Create();
        Assert.False(CatalogSignature.Verify(Data, sig, rsa.ExportSubjectPublicKeyInfoPem()));
    }

    [Fact]
    public void RepoPublicKey_IsAP256Key()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "catalogo")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var pem = File.ReadAllText(Path.Combine(dir!.FullName, "catalogo", "chiave-pubblica.pem"));
        Assert.DoesNotContain("PRIVATE", pem);
        using var k = ECDsa.Create();
        k.ImportFromPem(pem);
        Assert.Equal(256, k.KeySize);
        // La chiave dentro la DLL e' quella del repo.
        Assert.Equal(Normalize(pem), Normalize(CatalogSignature.EmbeddedPublicKey));
    }

    private static string Normalize(string pem) => pem.ReplaceLineEndings("\n").Trim();
}
