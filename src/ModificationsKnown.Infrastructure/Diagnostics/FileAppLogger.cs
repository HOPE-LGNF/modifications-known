using System.Text;
using System.Text.RegularExpressions;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Infrastructure.Storage;

namespace ModificationsKnown.Infrastructure.Diagnostics;

public sealed class FileAppLogger : IAppLogger
{
    private readonly object _gate = new();
    private readonly string _sessionFile;
    private readonly Func<bool>? _anonymizeConsole;
    private readonly Func<string?>? _apiKey;
    private readonly TextWriter _console;
    private static readonly Regex AuthorizationParameter = new(
        @"(?<prefix>[?&](?:key|apikey|api_key|token|md5|signature)=|\bapi[-_]?key\s*[:=]\s*|\bAuthorization:\s*(?:Bearer|Basic)\s+)[^&#\s""']+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public FileAppLogger(Func<bool>? anonymizeConsole = null, Func<string?>? apiKey = null,
        string? logDirectory = null, TextWriter? console = null)
    {
        _anonymizeConsole = anonymizeConsole;
        _apiKey = apiKey;
        _console = console ?? Console.Out;
        LogDirectory = logDirectory ?? AppPaths.LogsDirectory;
        Directory.CreateDirectory(LogDirectory);
        _sessionFile = Path.Combine(LogDirectory, $"launcher-{DateTime.Now:yyyyMMdd-HHmmss}.log");
    }

    public string LogDirectory { get; }

    public void Debug(string message) => Write("DEBUG", message);

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message}{Environment.NewLine}{exception}");

    public async Task<string> ReadRecentAsync(int maxCharacters = 60_000, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_sessionFile)) return string.Empty;

        await using var stream = new FileStream(
            _sessionFile,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            useAsync: true);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(cancellationToken);
        return text.Length <= maxCharacters ? text : text[^maxCharacters..];
    }

    private void Write(string level, string message)
    {
        var key = _apiKey?.Invoke();
        if (!string.IsNullOrWhiteSpace(key)) message = message.Replace(key, "***", StringComparison.Ordinal);
        message = AuthorizationParameter.Replace(message, "${prefix}***");
        var prefix = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [{level}] ";
        var line = prefix + message;

        lock (_gate)
        {
            try
            {
                File.AppendAllText(_sessionFile, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Logging must never take down the launcher.
            }
        }

        System.Diagnostics.Debug.WriteLine(line);

        try
        {
            _console.WriteLine(_anonymizeConsole?.Invoke() == true ? prefix + UserNameRedactor.Local.Redact(message) : line);
        }
        catch
        {
            // No console is attached.
        }
    }
}
