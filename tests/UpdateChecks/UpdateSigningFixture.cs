using System.Security.Cryptography;
using System.Text.Json;
using ICeClass.Updates;

internal sealed class UpdateSigningFixture : IDisposable
{
    private readonly RSA _key = RSA.Create(2048);
    internal string PublicKeyPem => _key.ExportSubjectPublicKeyInfoPem();
    internal UpdateTrust Trust => new(PublicKeyPem);

    internal UpdatePlan Sign(string product, UpdatePlan plan)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = 1,
            product,
            plan.Version,
            files = plan.Files.Select(file => new
            {
                file.Path, file.Size, file.Sha256,
                deltas = file.Deltas.Select(delta => new { delta.SourceSha256, delta.Size, delta.Sha256 }),
            }),
        }, IncrementalUpdates.Json);
        return plan with
        {
            SignedManifest = Convert.ToBase64String(bytes),
            Signature = Convert.ToBase64String(_key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)),
        };
    }

    internal PreparedUpdate Pending(string product, string version, string executable, List<PreparedFile> files)
    {
        var plan = Sign(product, new() { Version = version, Files = files.Select(file => new UpdateFile
        {
            Path = file.Path, Size = file.Size, Sha256 = file.Sha256,
        }).ToList() });
        return new(version, executable, files, plan.SignedManifest, plan.Signature);
    }

    public void Dispose() => _key.Dispose();
}
