using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModificationsKnown.Core.Updates;

if (OperatingSystem.IsWindows() && !Console.IsInputRedirected && !Console.IsOutputRedirected && !Console.IsErrorRedirected)
{
    Console.OutputEncoding = Encoding.UTF8;
    if (args.Length == 0) return SigningKeys.FirstRun();
}

try
{
    switch (args)
    {
        case ["init", var privateDirectory, var publicDirectory]:
            SigningKeys.Initialize(privateDirectory, publicDirectory);
            break;
        case ["public", var encryptedPem, var destination]:
            SigningKeys.RecoverPublic(encryptedPem, destination);
            break;
        case ["sign", var exe, var tag, var directory, var privatePem, var publicPem]:
            Sign(exe, tag, directory, privatePem, publicPem);
            break;
        case ["verify-signed", var exe, var tag, var directory, var publicPem]:
        {
            var release = CheckManifest(exe, tag, directory);
            var signature = ReadBounded(SignaturePath(directory), ManifestSignatures.MaxSignatureBytes);
            var keyId = ManifestSignatures.Verify(release.Bytes, signature, [ReadPublic(publicPem)]);
            Console.WriteLine($"Verified signed manifest and executable for {tag} with key {keyId}");
            break;
        }
        case ["--verify", var exe, var tag, var directory]:
            CheckManifest(exe, tag, directory);
            Console.WriteLine($"Verified {ManifestPath(directory)} for {tag}");
            break;
        case [var exe, var tag, var directory]:
        {
            var release = Generate(exe, tag, directory);
            Directory.CreateDirectory(directory);
            var path = ManifestPath(directory);
            WriteNew(path, release.Bytes);
            Console.WriteLine($"Local manifest: {path} ({release.Size} bytes, SHA-256 {release.Sha256})");
            break;
        }
        default:
            throw new ArgumentException("""
                Usage: ReleaseManifest [--verify] <exe> <vMAJOR.MINOR.PATCH> <directory>
                       ReleaseManifest init <private-directory> <public-directory>
                       ReleaseManifest public <encrypted-private-pem> <public-directory>
                       ReleaseManifest sign <exe> <tag> <directory> <encrypted-private-pem> <public-pem>
                       ReleaseManifest verify-signed <exe> <tag> <directory> <public-pem>
                Keep private keys outside Git and releases, preferably under local %LOCALAPPDATA%.
                """);
    }
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static string ManifestPath(string directory) => Path.Combine(Path.GetFullPath(directory), "latest.json");
static string SignaturePath(string directory) => ManifestPath(directory) + ".sig";
static string ReadPublic(string path) => Encoding.UTF8.GetString(ReadBounded(path, 4096));

static byte[] ReadBounded(string path, int maximum)
{
    using var stream = File.OpenRead(path);
    var length = stream.Length;
    if (length > maximum) throw new InvalidDataException("File exceeds the size limit.");
    var bytes = new byte[length];
    stream.ReadExactly(bytes);
    if (stream.ReadByte() != -1) throw new InvalidDataException("File changed while reading.");
    return bytes;
}

static void WriteNew(string path, byte[] bytes)
{
    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    stream.Write(bytes);
}

static void Sign(string exe, string tag, string directory, string privatePem, string publicPem)
{
    var release = CheckManifest(exe, tag, directory);
    var signaturePath = SignaturePath(directory);
    if (Path.Exists(signaturePath)) throw new IOException("Refusing to overwrite latest.json.sig.");
    var pem = ReadPublic(publicPem);
    using var publicKey = ManifestSignatures.ImportPublic(pem);
    var keyId = ManifestSignatures.KeyId(publicKey);
    SigningKeys.CheckLocation(Path.GetDirectoryName(Path.GetFullPath(privatePem))!, directory,
        Path.GetDirectoryName(Path.GetFullPath(exe))!);
    SigningKeys.Confirm(tag, release.Sha256, keyId);
    using var privateKey = SigningKeys.Unlock(privatePem);
    if (ManifestSignatures.KeyId(privateKey) != keyId)
        throw new CryptographicException("The private key does not match the selected public key.");
    var signature = ManifestSignatures.Sign(privateKey, release.Bytes);
    ManifestSignatures.Verify(release.Bytes, signature, [pem]);
    // Both files can be replaced while the maintainer reviews the prompt.
    if (!CheckManifest(exe, tag, directory).Bytes.AsSpan().SequenceEqual(release.Bytes))
        throw new InvalidDataException("Release changed during confirmation.");
    WriteNew(signaturePath, signature);
    Console.WriteLine($"Signed and verified latest.json for {tag} with key {keyId}");
}

static (byte[] Bytes, string Sha256) CheckManifest(string exe, string tag, string directory)
{
    var expected = Generate(exe, tag, directory);
    var actual = ReadBounded(ManifestPath(directory), expected.Bytes.Length);
    if (!actual.AsSpan().SequenceEqual(expected.Bytes))
        throw new InvalidDataException("Manifest differs from the generated bytes for this release.");
    return (actual, expected.Sha256);
}

static (byte[] Bytes, string Sha256, long Size) Generate(string exePath, string tag, string directory)
{
    if (!tag.StartsWith('v') || !Version.TryParse(tag[1..], out var parsed) ||
        parsed.Build < 0 || parsed.Revision >= 0 || parsed.ToString() != tag[1..] ||
        parsed.Major > ushort.MaxValue || parsed.Minor > ushort.MaxValue || parsed.Build > ushort.MaxValue)
        throw new ArgumentException("Expected a stable tag such as v0.7.1.");
    if (exePath.Split('/', '\\').Contains("..") || directory.Split('/', '\\').Contains(".."))
        throw new ArgumentException("Parent path segments are not allowed.");

    var file = new FileInfo(exePath);
    if (!file.Exists || file.LinkTarget != null ||
        (file.Name != "ModificationsKnown.exe" && file.Name != $"ModificationsKnown-{tag}-win-x64.exe"))
        throw new ArgumentException("Expected the final ModificationsKnown.exe or the matching versioned win-x64 executable.");

    using var exe = file.OpenRead();
    var version = tag[1..];
    CheckBundle(exe, version);
    exe.Position = 0;
    var asset = new
    {
        url = $"https://github.com/HOPE-LGNF/modifications-known/releases/download/{tag}/{file.Name}",
        sha256 = Convert.ToHexString(SHA256.HashData(exe)).ToLowerInvariant(),
        size = exe.Length
    };
    var manifest = new
    {
        schemaVersion = 1,
        version,
        tag,
        channel = "stable",
        assets = new Dictionary<string, object> { ["win-x64"] = asset }
    };
    var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
    var bytes = Encoding.UTF8.GetBytes(json.ReplaceLineEndings("\n"));
    return (bytes, asset.sha256, asset.size);
}

// The .NET 8 single-file host stores a little-endian bundle offset just before its signature.
// Read the v6 bundle table without executing the binary or relying on Windows version APIs.
static void CheckBundle(FileStream exe, string version)
{
    using var host = new PEReader(exe, PEStreamOptions.LeaveOpen);
    if (host.PEHeaders.CoffHeader.Machine != Machine.Amd64 || host.PEHeaders.IsDll)
        throw new InvalidDataException("Expected a Windows x64 executable.");
    var data = host.GetSectionData(".data").GetContent().AsSpan();
    var marker = data.IndexOf(Convert.FromHexString("8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE"));
    if (marker < 8) throw new InvalidDataException("Missing .NET bundle signature.");
    var header = BinaryPrimitives.ReadInt64LittleEndian(data[(marker - 8)..]);
    exe.Position = header;
    using var table = new BinaryReader(exe, Encoding.UTF8, leaveOpen: true);
    if (table.ReadUInt32() != 6 || table.ReadUInt32() != 0)
        throw new InvalidDataException("Expected a .NET 8 single-file bundle.");
    int count = table.ReadInt32();
    _ = table.ReadString(); // Bundle ID
    exe.Position += 40; // deps.json and runtimeconfig.json offsets and sizes, then flags
    long appOffset = 0;
    int appSize = 0;
    for (int i = 0; i < count; i++)
    {
        var offset = table.ReadInt64();
        var size = table.ReadInt64();
        var compressed = table.ReadInt64();
        var type = table.ReadByte();
        var path = table.ReadString();
        if (path == "ModificationsKnown.dll" && type == 1 && compressed == 0)
        {
            appOffset = offset;
            appSize = checked((int)size);
        }
    }
    if (appOffset <= 0 || appSize <= 0 || appOffset > header - appSize)
        throw new InvalidDataException("Missing uncompressed ModificationsKnown.dll in the bundle.");

    exe.Position = appOffset;
    using var app = new PEReader(exe, PEStreamOptions.LeaveOpen | PEStreamOptions.PrefetchEntireImage, appSize);
    var metadata = app.GetMetadataReader();
    var assembly = metadata.GetAssemblyDefinition();
    if (metadata.GetString(assembly.Name) != "ModificationsKnown" || assembly.Version.ToString(3) != version)
        throw new InvalidDataException("The bundled application and tag disagree.");
    // Preview and stable builds can share the same numeric assembly version.
    foreach (var handle in assembly.GetCustomAttributes())
    {
        var attribute = metadata.GetCustomAttribute(handle);
        if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
        var parent = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
        if (parent.Kind != HandleKind.TypeReference ||
            metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)parent).Name) != "AssemblyInformationalVersionAttribute") continue;
        var value = metadata.GetBlobReader(attribute.Value);
        if (value.ReadUInt16() == 1 && value.ReadSerializedString()?.Split('+')[0] == version) return;
    }
    throw new InvalidDataException("Missing or mismatched stable product version.");
}
