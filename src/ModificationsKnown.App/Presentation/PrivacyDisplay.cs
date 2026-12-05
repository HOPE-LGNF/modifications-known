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

    public string FormatSavePath(string path) => HideUserName
        ? TogetherPlayer.Replace(UserNameRedactor.Local.RedactPaths(path), "${prefix}***") : path;

    public string Format(string text, bool pathsOnly = false) => !HideUserName ? text
        : pathsOnly ? UserNameRedactor.Local.RedactPaths(text) : UserNameRedactor.Local.Redact(text);
}
