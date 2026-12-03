using System.Security.Cryptography;

namespace ICeClass.Updates;

internal static class ReleaseSignatures
{
    internal static RSA OpenPublicKey(string pem)
    {
        if (!PemEncoding.TryFind(pem, out var fields) || !pem.AsSpan()[fields.Label].SequenceEqual("PUBLIC KEY") ||
            pem.AsSpan()[..fields.Location.Start].Trim().Length != 0 || pem.AsSpan()[fields.Location.End..].Trim().Length != 0)
            throw new CryptographicException("Expected a single RSA PUBLIC KEY PEM (SubjectPublicKeyInfo).");
        var key = RSA.Create();
        try
        {
            key.ImportFromPem(pem);
            if (key.KeySize < 2048) throw new CryptographicException("The RSA release key must be at least 2048 bits.");
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    internal static bool Verify(RSA key, byte[] data, byte[] signature) =>
        signature.Length == key.KeySize / 8 && key.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
}
