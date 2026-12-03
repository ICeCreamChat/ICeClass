using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ICeClass.Updates;

internal sealed record VideoBoothReceipt(int Schema, string Purpose, string Id, int HostApiVersion,
    string Runtime, string Version, long Size, string Sha256)
{
    internal const string PluginId = "iceclass.video-booth";
    internal const int MaxReceiptBytes = 16 * 1024;
    private const int MaxSignatureBytes = 2048;
    private const long MaxZipBytes = 1024L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    internal static VideoBoothReceipt Verify(Stream receipt, Stream signature, RSA key)
    {
        var bytes = ReadReceipt(receipt);
        var decoded = Convert.FromBase64String(Encoding.ASCII.GetString(ReadBounded(signature, MaxSignatureBytes)));
        if (!ReleaseSignatures.Verify(key, bytes, decoded))
            throw new CryptographicException("Invalid video booth receipt signature.");
        return Parse(bytes);
    }

    internal static byte[] ReadReceipt(Stream stream) => ReadBounded(stream, MaxReceiptBytes);

    internal static VideoBoothReceipt Parse(byte[] bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().Count() != 8 || root.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != 8)
            throw new InvalidDataException("Invalid video booth receipt fields.");

        var receipt = root.Deserialize<VideoBoothReceipt>(Json);
        if (receipt is not { Schema: 1, Purpose: "iceclass-video-booth-plugin", Id: PluginId, HostApiVersion: 1,
                Runtime: "win-x64" or "win-x86", Size: > 0 and <= MaxZipBytes, Sha256.Length: 64 } ||
            !receipt.Sha256.All(char.IsAsciiHexDigit) ||
            !System.Version.TryParse(receipt.Version, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString() != receipt.Version)
            throw new InvalidDataException("Invalid video booth receipt schema, purpose, runtime, version, size or SHA-256.");
        return receipt;
    }

    private static byte[] ReadBounded(Stream stream, int limit)
    {
        var bytes = new byte[limit + 1];
        var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (read == 0 || read > limit) throw new InvalidDataException("Invalid video booth receipt or signature length.");
        return bytes[..read];
    }
}
