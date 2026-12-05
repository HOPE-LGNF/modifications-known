using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using ModificationsKnown.Core.Diagnostics;

namespace ModificationsKnown.App.Presentation;

/// <summary>The same live preference is observed by every open window and data template.</summary>
public sealed partial class PrivacyDisplay : ObservableObject
{
    public static PrivacyDisplay Current { get; } = new();

    [ObservableProperty]
    private bool _hideUserName;

    // Logger callbacks also run on background threads.
    public volatile bool AnonymizeConsole;

    // Together stores player IDs directly under the session, or under a named debug map.
    private static readonly Regex TogetherPlayer = new(
        @"^(?<prefix>(?:mp_save|mp_debug_save(?:[\\/](?!NAME_|STEAM_)[^\\/]+)?|(?:slot_[0-9]+|autosave)\.mp)[\\/](?:NAME_|STEAM_))[^\\/]+(?=[\\/])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A value can be bound to text, tooltips and multiple open views. Their MultiBindings
    // update synchronously, but only the first one needs to scan this immutable string.
    // Weak keys release both the source and its display copy with the last consumer.
    private readonly ConditionalWeakTable<string, string> _fields = new();
    private readonly ConditionalWeakTable<string, string> _paths = new();
    private readonly ConditionalWeakTable<string, string> _savePaths = new();

    public string FormatSavePath(string path) => !HideUserName ? path : _savePaths.GetValue(path,
        static raw => TogetherPlayer.Replace(UserNameRedactor.Local.RedactPaths(raw), "${prefix}***"));

    public string Format(string text, bool pathsOnly = false) => !HideUserName ? text
        : pathsOnly ? _paths.GetValue(text, static raw => UserNameRedactor.Local.RedactPaths(raw))
        : _fields.GetValue(text, static raw => UserNameRedactor.Local.Redact(raw));
}
