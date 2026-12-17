using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ICeClass.Updates;

try
{
    switch (args)
    {
        case ["check-key"]:
            using (var key = OpenSigningKey()) { }
            break;
        case ["sign", var input, var output]:
            SignManifest(ReadManifest(input), output);
            break;
        case ["sign-video-booth", var input, var output, var runtime, var archivePath]:
            using (var file = File.OpenRead(input))
            {
                var receipt = VideoBoothReceipt.ReadReceipt(file);
                VerifyVideoBoothArchive(VideoBoothReceipt.Parse(receipt), runtime, archivePath);
                SignManifest(receipt, output);
            }
            break;
        case ["verify-video-booth", var input, var signaturePath, var runtime, var archivePath]:
            using (var receipt = File.OpenRead(input))
            using (var signature = File.OpenRead(signaturePath))
            using (var publicKey = OpenPublicKey())
                VerifyVideoBoothArchive(VideoBoothReceipt.Verify(receipt, signature, publicKey), runtime, archivePath);
            Console.WriteLine("Verified video booth package: " + Path.GetFileName(archivePath));
            break;
        case ["verify-manifest", var input, var signaturePath]:
            _ = ReadVerifiedManifest(input, signaturePath);
            break;
        case ["verify-archive", var input, var signaturePath, var expectedVersion, var archivePath]:
            VerifyArchive(input, signaturePath, expectedVersion, archivePath);
            Console.WriteLine("Verified release archive: " + Path.GetFileName(archivePath));
            break;
        case ["verify-school-archive", var input, var signaturePath, var expectedVersion, var archivePath]:
            VerifySchoolArchive(input, signaturePath, expectedVersion, archivePath);
            Console.WriteLine("Verified school archive contents: " + Path.GetFileName(archivePath));
            break;
        default:
            throw new ArgumentException("Use check-key, sign / verify-manifest <manifest> <signature>, " +
                "verify-archive / verify-school-archive <manifest> <signature> <version> <zip>, or " +
                "sign-video-booth / verify-video-booth <receipt> <signature> <runtime> <zip>.");
    }
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static RSA OpenPublicKey() => ReleaseSignatures.OpenPublicKey(ReadKey("ICECLASS_UPDATE_PUBLIC_KEY_FILE"));

static RSA OpenSigningKey()
{
    using var publicKey = OpenPublicKey();
    var key = RSA.Create();
    try
    {
        key.ImportFromPem(ReadKey("ICECLASS_UPDATE_PRIVATE_KEY_FILE"));
        if (!key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(publicKey.ExportSubjectPublicKeyInfo()))
            throw new CryptographicException("The release signing key does not match the build public key.");
        var challenge = new byte[] { 1 };
        _ = key.SignData(challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return key;
    }
    catch
    {
        key.Dispose();
        throw;
    }
}

static string ReadKey(string variable)
{
    var path = Environment.GetEnvironmentVariable(variable);
    if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException($"Set {variable} to the PEM file path.");
    return File.ReadAllText(path);
}

static byte[] ReadManifest(string path)
{
    using var file = File.OpenRead(path);
    if (file.Length is < 1 or > 128 * 1024) throw new InvalidDataException("Invalid release manifest length.");
    var bytes = new byte[(int)file.Length];
    file.ReadExactly(bytes);
    return bytes;
}

static void SignManifest(byte[] manifest, string output)
{
    using var key = OpenSigningKey();
    var signature = key.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var publicKey = OpenPublicKey();
    if (!ReleaseSignatures.Verify(publicKey, manifest, signature))
        throw new CryptographicException("Release manifest signature could not be verified.");
    File.WriteAllText(output, Convert.ToBase64String(signature) + "\n");
}

static void VerifyVideoBoothArchive(VideoBoothReceipt receipt, string expectedRuntime, string archivePath)
{
    if (receipt.Runtime != expectedRuntime)
        throw new InvalidDataException("The video booth receipt does not match the expected runtime.");
    using var file = File.OpenRead(archivePath);
    if (file.Length != receipt.Size ||
        !Convert.ToHexString(SHA256.HashData(file)).Equals(receipt.Sha256, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("The ZIP does not match the video booth receipt.");

    file.Position = 0;
    using var archive = new ZipArchive(file, ZipArchiveMode.Read);
    const string entryPoint = "ICeClass.VideoBooth.exe";
    if (archive.GetEntry("plugin.json") is not { Length: > 0 and <= VideoBoothReceipt.MaxReceiptBytes } entry ||
        archive.GetEntry(entryPoint) is not { Length: >= 70 })
        throw new InvalidDataException("The video booth ZIP is missing its plugin manifest or entry point.");

    using var source = entry.Open();
    using var json = JsonDocument.Parse(VideoBoothReceipt.ReadReceipt(source));
    var plugin = json.RootElement;
    if (plugin.GetProperty("schemaVersion").GetInt32() != 1 ||
        plugin.GetProperty("hostApiVersion").GetInt32() != receipt.HostApiVersion ||
        plugin.GetProperty("id").GetString() != receipt.Id || plugin.GetProperty("name").GetString() != "视频展台" ||
        plugin.GetProperty("version").GetString() != receipt.Version || plugin.GetProperty("runtime").GetString() != receipt.Runtime ||
        plugin.GetProperty("entryPoint").GetString() != entryPoint)
        throw new InvalidDataException("The plugin manifest does not match the video booth receipt.");
}

static byte[] ReadVerifiedManifest(string input, string signaturePath)
{
    var manifest = ReadManifest(input);
    var signature = Convert.FromBase64String(File.ReadAllText(signaturePath));
    using var key = OpenPublicKey();
    if (!ReleaseSignatures.Verify(key, manifest, signature)) throw new CryptographicException("Invalid release manifest signature.");
    return manifest;
}

static void VerifyArchive(string input, string signaturePath, string expectedVersion, string archivePath)
{
    var manifest = ReadVerifiedManifest(input, signaturePath);
    var release = JsonSerializer.Deserialize<ArchiveManifest>(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    if (release is null || release.Schema != 1 || release.Purpose != "iceclass-install-archives" || release.Version != expectedVersion)
        throw new InvalidDataException("The signed archive manifest does not match the expected release version and format.");
    var entry = release.Files.SingleOrDefault(file => file.Name == Path.GetFileName(archivePath))
        ?? throw new InvalidDataException("The ZIP filename is not part of the signed release.");
    using var archive = File.OpenRead(archivePath);
    if (archive.Length != entry.Size || !Convert.ToHexString(SHA256.HashData(archive)).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("The downloaded ZIP does not match the signed release.");
}

static void VerifySchoolArchive(string input, string signaturePath, string expectedVersion, string archivePath)
{
    var manifest = ReadVerifiedManifest(input, signaturePath);
    var release = JsonSerializer.Deserialize<SchoolDownloadManifest>(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    if (release is not { Schema: 1, Purpose: "iceclass-school-downloads", Archives.Length: 2 or 4 } || release.Version != expectedVersion)
        throw new InvalidDataException("The signed school download manifest does not match the expected release version and format.");
    if (!Version.TryParse(expectedVersion, out var version) ||
        release.Archives.Length != (version >= new Version(2, 5, 46) ? 2 : 4))
        throw new InvalidDataException("Unexpected school archive count for this release.");

    var archives = new Dictionary<string, SchoolArchive>(StringComparer.Ordinal);
    foreach (var item in release.Archives)
    {
        if (item?.Name is not ("ICeClass-classroom.zip" or "ICeClass-classroom-offline.zip" or "ICeClass-teacher.zip" or "ICeClass-teacher-offline.zip") ||
            (release.Archives.Length == 2 && !item.Name.EndsWith("-offline.zip", StringComparison.Ordinal)) ||
            !archives.TryAdd(item.Name, item))
            throw new InvalidDataException("Invalid or duplicate school archive name in the signed manifest.");
    }
    if (!archives.TryGetValue(Path.GetFileName(archivePath), out var selected) || selected.Files is not { Length: > 0 })
        throw new InvalidDataException("The ZIP filename is not part of the signed school downloads.");

    var files = new Dictionary<string, ArchiveFile>(StringComparer.OrdinalIgnoreCase);
    foreach (var file in selected.Files)
    {
        if (file is null || !IsSafeMemberName(file.Name) || file.Size < 0 ||
            file.Sha256 is not { Length: 64 } || !file.Sha256.All(Uri.IsHexDigit) || !files.TryAdd(file.Name, file))
            throw new InvalidDataException("Invalid or duplicate member in the signed school download manifest.");
    }
    foreach (var name in files.Keys)
    {
        for (var slash = name.LastIndexOf('/'); slash >= 0; slash = name.LastIndexOf('/', slash - 1))
            if (files.ContainsKey(name[..slash]))
                throw new InvalidDataException("A school archive member conflicts with a directory.");
    }

    using var source = File.OpenRead(archivePath);
    using var archive = new ZipArchive(source, ZipArchiveMode.Read);
    if (archive.Entries.Count != files.Count)
        throw new InvalidDataException("The ZIP member count differs from the signed school download.");
    var buffer = new byte[128 * 1024];
    foreach (var entry in archive.Entries)
    {
        if (!files.Remove(entry.FullName, out var expected) || entry.FullName != expected.Name)
            throw new InvalidDataException("Unexpected or duplicate ZIP member.");
        VerifySchoolMember(entry, expected, buffer);
    }
}

static bool IsSafeMemberName(string? name)
{
    if (string.IsNullOrEmpty(name) || name.IndexOfAny(['\\', ':', '<', '>', '"', '|', '?', '*']) >= 0 || name.Any(char.IsControl))
        return false;
    foreach (var part in name.Split('/'))
    {
        if (part.Length is 0 or > 255 || part.EndsWith('.') || part.EndsWith(' '))
            return false;
        var stem = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
             "123456789¹²³".Contains(stem[3])))
            return false;
    }
    return true;
}

static void VerifySchoolMember(ZipArchiveEntry entry, ArchiveFile expected, byte[] buffer)
{
    var attributes = entry.ExternalAttributes;
    // Some producers leave the Unix type unset for regular files.
    var unixType = (attributes >> 16) & 0xf000;
    const int dosVolumeLabel = 0x08;
    const FileAttributes nonFileAttributes = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device;
    if (unixType is not (0 or 0x8000) || (attributes & ((int)nonFileAttributes | dosVolumeLabel)) != 0)
        throw new InvalidDataException("School downloads must contain regular file entries.");
    if (entry.Length != expected.Size)
        throw new InvalidDataException($"Wrong ZIP member length: {expected.Name}");

    using var contents = entry.Open();
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var remaining = expected.Size;
    int read;
    while ((read = contents.Read(buffer)) != 0)
    {
        if (read > remaining) throw new InvalidDataException($"Wrong ZIP member length: {expected.Name}");
        remaining -= read;
        hash.AppendData(buffer, 0, read);
    }
    if (remaining != 0 || !Convert.ToHexString(hash.GetHashAndReset()).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException($"ZIP member failed integrity verification: {expected.Name}");
}

internal sealed record ArchiveManifest(int Schema, string Purpose, string Version, ArchiveFile[] Files);
internal sealed record ArchiveFile(string Name, long Size, string Sha256);
internal sealed record SchoolDownloadManifest(int Schema, string Purpose, string Version, SchoolArchive[] Archives);
internal sealed record SchoolArchive(string Name, ArchiveFile[] Files);
