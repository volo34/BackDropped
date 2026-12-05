using System.Security.Cryptography;

namespace BackDropped.Core;

/// <summary>
/// Firma del catalogo dei modelli (spec Fase 2e §3): ECDSA P-256 su SHA-256 dei byte esatti di
/// catalogo.json. Il file .sig e' la firma DER (come «openssl dgst -sha256 -sign») in base64 su
/// una riga, cosi' si legge nei diff e si verifica anche con openssl. Le chiavi sono PEM: la
/// privata PKCS#8 (fuori dal repository), la pubblica SubjectPublicKeyInfo (inclusa nell'app).
/// </summary>
public static class CatalogSignature
{
    /// <summary>La chiave pubblica del progetto (catalogo/chiave-pubblica.pem), inclusa nella DLL.</summary>
    public static string EmbeddedPublicKey { get; } = ReadEmbeddedKey();

    private static string ReadEmbeddedKey()
    {
        using var stream = typeof(CatalogSignature).Assembly.GetManifestResourceStream("chiave-pubblica.pem")
            ?? throw new InvalidOperationException("Chiave pubblica del catalogo mancante nella DLL.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static (string PrivatePem, string PublicPem) GenerateKeys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportPkcs8PrivateKeyPem(), key.ExportSubjectPublicKeyInfoPem());
    }

    /// <summary>La chiave pubblica PEM di una privata PEM (lo strumento la confronta con quella del repo).</summary>
    public static string PublicFromPrivate(string privatePem)
    {
        using var key = ImportP256(privatePem);
        return key.ExportSubjectPublicKeyInfoPem();
    }

    public static string Sign(byte[] data, string privatePem)
    {
        using var key = ImportP256(privatePem);
        return Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }

    /// <summary>Vero solo con una firma valida di una chiave P-256. Non lancia mai: tutto il resto e' falso.</summary>
    public static bool Verify(byte[] data, string signatureText, string publicPem)
    {
        try
        {
            var sig = Convert.FromBase64String(signatureText.Trim());
            using var key = ImportP256(publicPem);
            return key.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    private static ECDsa ImportP256(string pem)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(pem);
            var curve = key.ExportParameters(false).Curve;
            if (key.KeySize != 256 || !curve.IsNamed || curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new CryptographicException("la chiave non è ECDSA P-256");
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }
}
