using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Saves;

namespace ModificationsKnown.App.Services;

public sealed record InstanceSaveProfile(string Path, bool? IsLive, SaveProfileSnapshot Snapshot);

public interface ISaveProfileSource
{
    string? ManagedProfilesRoot { get; }
    InstanceSaveProfile Read(GameInstallation installation, CancellationToken cancellationToken);
    SaveProfileSnapshot ReadArchive(GameInstallation installation, string profile, string groupId, CancellationToken token)
    {
        var path = SaveGroupStore.GetArchiveDirectory(profile, groupId);
        SaveGroupPath.DirectoryPresent(path);
        return SaveProfileReader.Read(path, installation, token);
    }
    bool? IsLive(string profile);
    string GetProfileDirectory(GameInstallation installation);
}

/// <summary>Inspect existing profiles and the live junction without invoking launch-time isolation or migration.</summary>
public sealed class SaveProfileSource(SaveIsolationService isolation) : ISaveProfileSource
{
    public string ManagedProfilesRoot => isolation.ProfilesRoot;

    public InstanceSaveProfile Read(GameInstallation installation, CancellationToken cancellationToken)
    {
        var profile = GetProfileDirectory(installation);
        return new(profile, IsLive(profile), SaveProfileReader.Read(profile, installation, cancellationToken));
    }

    public string GetProfileDirectory(GameInstallation installation) => isolation.GetProfileDirectory(installation);

    public bool? IsLive(string profile)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var live = new DirectoryInfo(isolation.GetLiveSaveDirectory());
            if (!File.GetAttributes(live.FullName).HasFlag(FileAttributes.ReparsePoint)) return false;
            var target = live.ResolveLinkTarget(false);
            if (target is null) return null;
            return string.Equals(Path.TrimEndingDirectorySeparator(target.FullName),
                Path.TrimEndingDirectorySeparator(profile), StringComparison.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
