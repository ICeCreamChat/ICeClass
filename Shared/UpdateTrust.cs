using System.Security.Cryptography;
using System.Text.Json;

namespace ICeClass.Updates;

internal sealed class UpdateTrustException(string message) : IOException(message);

internal sealed record ReleaseUpdateManifest(int Schema, string Product, string Version, List<UpdateFile> Files);

internal sealed class UpdateTrust(string? publicKeyPem)
{
    internal const string Unsigned = "此更新缺少发布签名，已停止自动更新。请联系管理员或使用从官方渠道核验的安装包。";
    private const string Untrusted = "更新未通过发布签名校验。请联系管理员核对发布包。";
    private const int MaxManifestBytes = 128 * 1024;
    private const string ResourceName = "ICeClass.Update.ReleasePublicKey.pem";

    internal static UpdateTrust Pinned { get; } = new(ReadBuildKey());

    internal ReleaseUpdateManifest Verify(string? manifestBase64, string? signatureBase64, string executableName)
    {
        if (string.IsNullOrWhiteSpace(manifestBase64) || string.IsNullOrWhiteSpace(signatureBase64))
            throw new UpdateTrustException(Unsigned);
        if (string.IsNullOrWhiteSpace(publicKeyPem))
            throw new UpdateTrustException("此客户端未配置发布公钥，无法自动更新。请使用从官方渠道核验的安装包。");

        ReleaseUpdateManifest? manifest;
        try
        {
            if (manifestBase64.Length > 4 * ((MaxManifestBytes + 2) / 3) || signatureBase64.Length > 2048)
                throw new UpdateTrustException(Untrusted);
            var data = Convert.FromBase64String(manifestBase64);
            var signature = Convert.FromBase64String(signatureBase64);
            using var key = ReleaseSignatures.OpenPublicKey(publicKeyPem);
            if (data.Length > MaxManifestBytes || !ReleaseSignatures.Verify(key, data, signature))
                throw new UpdateTrustException(Untrusted);
            manifest = JsonSerializer.Deserialize<ReleaseUpdateManifest>(data, IncrementalUpdates.Json);
        }
        catch (Exception error) when (error is FormatException or CryptographicException or JsonException)
        {
            throw new UpdateTrustException(Untrusted);
        }

        var product = executableName switch { "ICeClass.exe" => "classroom", "ICeClass.Desktop.exe" => "teacher", _ => "" };
        if (manifest is null || manifest.Schema != 1 || product.Length == 0 || manifest.Product != product ||
            !IncrementalUpdates.TryVersion(manifest.Version, out _))
            throw new UpdateTrustException("更新签名清单的客户端类型、版本或格式不匹配。");
        IncrementalUpdates.ValidateFiles(manifest.Files, executableName);
        return manifest;
    }

    private static string? ReadBuildKey()
    {
        using var stream = typeof(UpdateTrust).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
