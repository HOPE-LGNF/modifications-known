using System.Text;
using System.Text.RegularExpressions;

namespace ModificationsKnown.Core.Diagnostics;

/// <summary>Formats display copies of known local identities. Never use the output as a path.</summary>
public sealed class UserNameRedactor
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private readonly Regex[] _profiles;
    private readonly Regex? _userToken;

    public static UserNameRedactor Local { get; } = new(Environment.UserName,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetEnvironmentVariable("USERPROFILE"), Environment.GetEnvironmentVariable("HOME"));

    public UserNameRedactor(string userName, params string?[] profiles)
    {
        _profiles = profiles.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!.Replace('\\', '/').TrimEnd('/'))
            .Where(path => path.StartsWith('/') || path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1..3] == ":/")
            .Distinct(StringComparer.Ordinal)
            .Select(ProfilePattern).ToArray();

        // A bare name is ambiguous in a mod title, filename or author credit. Match an
        // entire field (including quoted UI fields) or a labelled account token.
        if (!string.IsNullOrWhiteSpace(userName))
        {
            var name = "(?<identity>" + Regex.Escape(userName) + ")";
            _userToken = new Regex(@"(?<prefix>^\s*)" + name + @"(?=\s*$)|"
                + @"(?<=「)" + name + @"(?=」)|"
                + @"(?<prefix>(?<![\w])(?:username|user|用户名|用户)\s*[:=：]\s*[""']?)"
                + name + @"(?=$|[\s,;""'，；。)\]])", Options);
        }
    }

    private static Regex ProfilePattern(string profile)
    {
        var split = profile.LastIndexOf('/');
        var parent = string.Join(@"[\\/]", profile[..(split + 1)].Split('/').Select(Regex.Escape));
        var windows = profile.Length > 1 && profile[1] == ':' || profile.StartsWith("//", StringComparison.Ordinal);
        var boundary = windows ? @"(?<![\da-zA-Z])" : @"(?<![\w./\\-])";
        return new Regex(boundary + "(?<prefix>" + parent + ")(?<identity>" + Regex.Escape(profile[(split + 1)..]) + ")"
            + @"(?=$|[\\/""'\r\n，。；）」]|[.,;:!?)](?=\s|$)|\s+(?:$|->|→|—|--))", windows ? Options : RegexOptions.CultureInvariant);
    }

    /// <summary>Applies an edit to the original value. A mask is one indivisible token. An edit
    /// inside its three stars is ignored; selecting the whole token replaces the underlying name.</summary>
    public string ApplyDisplayEdit(string raw, string edited)
    {
        var shown = Redact(raw);
        if (shown == raw) return edited;
        if (shown == edited) return raw;
        var start = 0;
        while (start < shown.Length && start < edited.Length && shown[start] == edited[start]) start++;
        var suffix = 0;
        while (suffix < shown.Length - start && suffix < edited.Length - start && shown[^(suffix + 1)] == edited[^(suffix + 1)]) suffix++;

        var end = shown.Length - suffix;
        var rawStart = start;
        var rawEnd = end;
        var shift = 0;
        var inserted = edited[start..(edited.Length - suffix)];
        if (inserted.Contains("***", StringComparison.Ordinal)) return raw;
        foreach (var span in Identities(raw, pathsOnly: false))
        {
            var maskStart = span.Index - shift;
            var maskEnd = maskStart + 3;
            if ((start > maskStart && start < maskEnd) || (end > maskStart && end < maskEnd)) return raw;
            var difference = span.Length - 3;
            if (start >= maskEnd) rawStart += difference;
            if (end >= maskEnd) rawEnd += difference;
            shift += difference;
        }
        return raw[..rawStart] + inserted + raw[rawEnd..];
    }

    private IEnumerable<(int Index, int Length)> Identities(string raw, bool pathsOnly)
    {
        var patterns = pathsOnly || _userToken is null ? _profiles.AsEnumerable() : _profiles.Append(_userToken);
        var matches = patterns.SelectMany(pattern => pattern.Matches(raw).Select(m => m.Groups["identity"]))
            .OrderBy(g => g.Index).ThenByDescending(g => g.Length);
        var end = 0;
        foreach (var match in matches)
        {
            if (match.Index < end) continue; // A shorter identity inside an already masked profile component.
            yield return (match.Index, match.Length);
            end = match.Index + match.Length;
        }
    }

    public string RedactPaths(string text) => Format(text, pathsOnly: true);
    public string Redact(string text) => Format(text, pathsOnly: false);

    private string Format(string text, bool pathsOnly)
    {
        // Most captions and mod summaries have neither a path nor a labelled user.
        // Avoid constructing and sorting match collections for those unchanged strings.
        if (text.AsSpan().IndexOfAny('/', '\\') < 0 && (pathsOnly || _userToken?.IsMatch(text) != true))
            return text;

        StringBuilder? result = null;
        var position = 0;
        foreach (var span in Identities(text, pathsOnly))
        {
            result ??= new StringBuilder(text.Length);
            result.Append(text, position, span.Index - position).Append("***");
            position = span.Index + span.Length;
        }
        return result?.Append(text, position, text.Length - position).ToString() ?? text;
    }
}
