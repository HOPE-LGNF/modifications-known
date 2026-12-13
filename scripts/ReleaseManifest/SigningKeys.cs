using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using ModificationsKnown.Core.Updates;

internal static class SigningKeys
{
    private const int MaxPasswordLength = 256;
    private const UnixFileMode UserOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static int FirstRun()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) return 1;
        var root = Path.Combine(local, "MK-Release-Keys");
        var secret = Path.Combine(root, "private");
        var publish = Path.Combine(root, "public");
        Console.WriteLine("MK  |  首次设置更新签名  ·  ECDSA P-256\n");
        Console.WriteLine($"仅自己保管的加密私钥目录  {secret}\n可以分享的公钥目录        {publish}\n");
        try
        {
            CheckLocation(secret, publish);
            if (Directory.Exists(secret) && Directory.EnumerateFileSystemEntries(secret).Any() ||
                Directory.Exists(publish) && Directory.EnumerateFileSystemEntries(publish).Any())
            {
                Console.WriteLine("已存在密钥文件。为避免误换密钥，本次不创建也不覆盖。\n如需找回公钥，请使用 public 命令。轮换密钥请使用新的独立目录。");
                return 0;
            }
            Console.WriteLine("请先在 Bitwarden 保存独立随机口令，建议 24 位以上。口令只在本地输入两次，输入时不显示字符。\n不要把口令或 private 文件夹发给任何人。\n");
            Console.Write("输入 CREATE 并按回车创建密钥，直接回车取消  ");
            if (Console.ReadLine() != "CREATE") return 0;
            Initialize(secret, publish);
            Console.WriteLine("\n已完成。请离线备份加密私钥。下一步只需将 public 目录中的 .public.pem 内置到 MK 并重新构建。\n请勿分享 private 目录。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally
        {
            Console.WriteLine("\n按任意键退出。");
            Console.ReadKey(intercept: true);
        }
    }

    public static void Initialize(string privateDirectory, string publicDirectory)
    {
        CheckLocation(privateDirectory, publicDirectory);
        RequireTerminal();
        Console.WriteLine("使用独立随机口令，建议 24 位以上。要求 16 至 256 个字符，包含至少 10 种不同的非空白字符。");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = ManifestSignatures.KeyId(key);
        var path = Path.Combine(privateDirectory, id + ".private.encrypted.pem");
        var encrypted = Encrypt(key);
        try
        {
            // The directory may have been replaced while waiting for passphrase confirmation.
            CheckLocation(privateDirectory, publicDirectory);
            using var stream = CreatePrivate(path);
            stream.Write(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
        }
        // If this write fails, `public` can recover the SPKI from the encrypted file.
        WritePublic(key, publicDirectory);
    }

    public static void RecoverPublic(string privatePem, string publicDirectory)
    {
        CheckLocation(Path.GetDirectoryName(Path.GetFullPath(privatePem))!, publicDirectory);
        using var key = Unlock(privatePem);
        WritePublic(key, publicDirectory);
    }

    private static void WritePublic(ECDsa key, string directory)
    {
        var id = ManifestSignatures.KeyId(key);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, id + ".public.pem");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(Encoding.ASCII.GetBytes(key.ExportSubjectPublicKeyInfoPem()));
        Console.WriteLine($"已保存公钥。密钥编号 {id}");
    }

    public static void CheckLocation(string privateDirectory, params string[] outputDirectories)
    {
        var outputs = outputDirectories.Select(d => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d))).ToArray();
        foreach (var output in outputs) RejectLinks(new DirectoryInfo(output));
        var folder = new DirectoryInfo(privateDirectory);
        RejectLinks(folder);
        for (var current = folder; current != null; current = current.Parent)
        {
            var path = Path.TrimEndingDirectorySeparator(current.FullName);
            if (outputs.Contains(path, StringComparer.OrdinalIgnoreCase) ||
                Path.Exists(Path.Combine(path, ".git")) ||
                (File.Exists(Path.Combine(path, "HEAD")) && Directory.Exists(Path.Combine(path, "objects"))) ||
                Path.Exists(Path.Combine(path, "latest.json")) ||
                Path.Exists(Path.Combine(path, "latest.json.sig")) ||
                File.Exists(Path.Combine(path, "ModificationsKnown.exe")) ||
                (current.Parent != null && current.Exists && current.EnumerateFiles("ModificationsKnown-v*-win-x64.exe",
                    new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }).Any()))
                throw new ArgumentException("Keep private keys outside Git, public and release directories. Use a private folder under local %LOCALAPPDATA%.");
        }
    }

    private static void RejectLinks(DirectoryInfo folder)
    {
        for (var current = folder; current != null; current = current.Parent)
            if (current.LinkTarget != null || (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new ArgumentException("Use a local directory without symbolic links or junctions.");
    }

    private static FileStream CreatePrivate(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (OperatingSystem.IsWindows())
        {
            using var user = WindowsIdentity.GetCurrent();
            var owner = new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, AccessControlType.Allow);
            var folderAcl = new DirectorySecurity();
            folderAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            folderAcl.AddAccessRule(owner);
            new DirectoryInfo(directory).Create(folderAcl);
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.AddAccessRule(owner);
            const FileSystemRights access = FileSystemRights.Write | FileSystemRights.Synchronize;
            return new FileInfo(path).Create(FileMode.CreateNew, access, FileShare.None, 4096, FileOptions.None, acl);
        }

        Directory.CreateDirectory(directory, UserOnly | UnixFileMode.UserExecute);
        if ((File.GetUnixFileMode(directory) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new IOException("Private directory must not be writable by other users.");
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = UserOnly
        });
    }

    private static byte[] Encrypt(ECDsa key)
    {
        Span<char> password = stackalloc char[MaxPasswordLength];
        Span<char> confirmation = stackalloc char[MaxPasswordLength];
        try
        {
            var first = ReadPassword("设置独立口令（输入时不显示）  ", password);
            var second = ReadPassword("再次输入口令  ", confirmation);
            if (!CryptographicOperations.FixedTimeEquals(MemoryMarshal.AsBytes(first), MemoryMarshal.AsBytes(second)))
                throw new ArgumentException("两次口令不一致，未生成密钥。");
            var parameters = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000);
            return Encoding.ASCII.GetBytes(key.ExportEncryptedPkcs8PrivateKeyPem(first, parameters));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(password));
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(confirmation));
        }
    }

    public static ECDsa Unlock(string path)
    {
        RequireTerminal();
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget != null)
            throw new InvalidDataException("Expected an encrypted PKCS#8 PEM file.");
        using var stream = file.OpenRead();
        var length = stream.Length;
        if (length is < 1 or > 16384)
            throw new InvalidDataException("Invalid encrypted key size.");
        var bytes = new byte[length];
        var text = new char[bytes.Length];
        Span<char> password = stackalloc char[MaxPasswordLength];
        var key = ECDsa.Create();
        try
        {
            stream.ReadExactly(bytes);
            var pem = text.AsSpan(0, Encoding.ASCII.GetChars(bytes, text)).Trim();
            if (stream.ReadByte() != -1 || !PemEncoding.TryFind(pem, out var part) ||
                !pem[part.Label].SequenceEqual("ENCRYPTED PRIVATE KEY") || pem[part.Location].Length != pem.Length)
                throw new InvalidDataException("Expected one encrypted PKCS#8 PEM.");
            key.ImportFromEncryptedPem(pem, ReadPassword("请输入私钥口令（输入时不显示）  ", password));
            _ = ManifestSignatures.KeyId(key);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(password));
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(text.AsSpan()));
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void RequireTerminal()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected || Console.IsErrorRedirected)
            throw new InvalidOperationException("An interactive terminal without redirection is required.");
    }

    public static void Confirm(string tag, string sha256, string id)
    {
        RequireTerminal();
        Console.WriteLine($"Tag: {tag}\nEXE SHA-256: {sha256}\nKey ID: {id}");
        Console.Write("请核对以上信息。输入 SIGN 确认签名，其他输入取消  ");
        if (Console.ReadLine() != "SIGN") throw new OperationCanceledException("Signing cancelled.");
    }

    private static ReadOnlySpan<char> ReadPassword(string prompt, Span<char> buffer)
    {
        // Initialize the console before showing the prompt so immediate input is not echoed on Unix.
        _ = Console.KeyAvailable;
        Console.Write(prompt);
        int count = 0;
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Escape) throw new OperationCanceledException("Cancelled.");
            if (key.Key == ConsoleKey.Backspace)
            {
                if (count > 0) buffer[--count] = '\0';
                continue;
            }
            if (char.IsControl(key.KeyChar)) continue;
            if (count == buffer.Length) throw new ArgumentException("口令过长，最多 256 个字符。");
            buffer[count++] = key.KeyChar;
        }
        Console.WriteLine();
        var password = buffer[..count];
        int distinct = 0;
        for (int i = 0; i < count; i++)
            if (!char.IsWhiteSpace(password[i]) && !password[..i].Contains(password[i])) distinct++;
        if (count < 16 || distinct < 10)
            throw new ArgumentException("口令至少 16 位，且需包含至少 10 种不同的非空白字符。");
        return password;
    }
}
