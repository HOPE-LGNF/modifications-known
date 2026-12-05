using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.Views;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Infrastructure.Saves;
using ModificationsKnown.Infrastructure.Storage;

namespace ModificationsKnown.App.Tests;

public sealed class InstanceDeletionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mk-delete-instance-");
    private readonly GameInstallation _game;
    private readonly GameInstanceStore _instances;
    private readonly InstanceDeletionService _deletion;
    private readonly SaveOperationGate _gate = new();
    private readonly string _profile;
    private readonly string _history;
    private readonly string _target;

    public InstanceDeletionTests()
    {
        var game = _root.CreateSubdirectory("game");
        _game = new(KnownGameProfiles.Full, game.FullName, null, true, false);
        var isolation = new SaveIsolationService(profilesRoot: Path.Combine(_root.FullName, "profiles"),
            liveSaveDirectory: Path.Combine(_root.FullName, "live"));
        _instances = new GameInstanceStore(Path.Combine(_root.FullName, "instances.json"));
        _instances.Upsert(_game);
        _deletion = new(_instances, new ModGroupStore(Path.Combine(_root.FullName, "mods.json")), new NexusManualMatchStore(),
            new JsonInstalledSourceStore(path: Path.Combine(_root.FullName, "sources.json")), isolation, operationGate: _gate);
        _profile = _deletion.GetProfileDirectory(_game);
        _history = SaveGroupStore.GetStorageDirectory(_profile);
        _target = Path.Combine(_root.FullName, "archive");
        Directory.CreateDirectory(_profile);
        File.WriteAllText(Path.Combine(_profile, "save.sv"), "active");
        File.WriteAllText(Path.Combine(_profile, "settings.json"), "shared");
    }

    private void AddHistory()
    {
        var store = new SaveGroupStore();
        File.WriteAllText(Path.Combine(_profile, "save.sv"), "older");
        var created = store.Create(_profile, "第二组");
        store.Switch(_profile, created.Groups.Single(group => group.Name == "第二组").Id);
        File.WriteAllText(Path.Combine(_profile, "save.sv"), "active");
        Directory.CreateDirectory(Path.Combine(_profile, "empty-slot"));
    }

    [Theory]
    [InlineData(SaveDisposition.Copy)]
    [InlineData(SaveDisposition.Move)]
    [InlineData(SaveDisposition.Keep)]
    public async Task GroupDispositionPreservesBothTreesAndSharedConfiguration(SaveDisposition disposition)
    {
        AddHistory();
        var report = await _deletion.ExecuteAsync(_game, new(disposition, _target, false));
        Assert.True(report.Success, string.Join("\n", report.Steps));
        Assert.Null(_instances.Get(_game.GameDirectory));
        Assert.Equal("active", File.ReadAllText(Path.Combine(_profile, "save.sv")));
        Assert.Equal("shared", File.ReadAllText(Path.Combine(_profile, "settings.json")));
        Assert.Equal("older", File.ReadAllText(Path.Combine(_history, SaveGroupStore.DefaultId, "save.sv")));
        if (disposition == SaveDisposition.Keep)
        {
            Assert.False(Directory.Exists(_target));
            return;
        }
        var archivedProfile = Path.Combine(_target, Path.GetFileName(_profile));
        Assert.Equal("active", File.ReadAllText(Path.Combine(archivedProfile, "save.sv")));
        Assert.True(Directory.Exists(Path.Combine(archivedProfile, "empty-slot")));
        var restored = new SaveGroupStore();
        Assert.Equal(2, restored.List(archivedProfile).Groups.Count);
        restored.Switch(archivedProfile, SaveGroupStore.DefaultId);
        Assert.Equal("older", File.ReadAllText(Path.Combine(archivedProfile, "save.sv")));
        Assert.Equal("shared", File.ReadAllText(Path.Combine(archivedProfile, "settings.json")));
    }

    [Theory]
    [InlineData(SaveDisposition.Copy)]
    [InlineData(SaveDisposition.Move)]
    public async Task LegacyArchiveStillUsesFlatDestination(SaveDisposition disposition)
    {
        var report = await _deletion.ExecuteAsync(_game, new(disposition, _target, false));
        Assert.True(report.Success, string.Join("\n", report.Steps));
        Assert.False(Directory.Exists(_profile));
        Assert.Equal("shared", File.ReadAllText(Path.Combine(_target, "settings.json")));
    }

    [Fact]
    public async Task LegacyMovePreservesReadOnlyFile()
    {
        var readOnly = Path.Combine(_profile, "readonly.sv");
        var destination = Path.Combine(_target, "readonly.sv");
        File.WriteAllText(readOnly, "old slot");
        File.SetAttributes(readOnly, File.GetAttributes(readOnly) | FileAttributes.ReadOnly);
        try
        {
            Assert.True((await _deletion.ExecuteAsync(_game, new(SaveDisposition.Move, _target, true))).Success);
            Assert.Equal("old slot", File.ReadAllText(destination));
            Assert.True(File.GetAttributes(destination).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            foreach (var path in new[] { readOnly, destination })
                if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Theory]
    [InlineData(SaveDisposition.Move)]
    [InlineData(SaveDisposition.Copy)]
    public async Task FailedGameFolderRemovalRestoresOriginalProfile(SaveDisposition disposition)
    {
        Directory.Delete(_game.GameDirectory);
        File.WriteAllText(_game.GameDirectory, "synthetic file occupying the folder path");
        Assert.True((await _deletion.ExecuteAsync(_game, new(disposition, _target, true))).Aborted);
        Assert.NotNull(_instances.Get(_game.GameDirectory));
        Assert.Equal("active", File.ReadAllText(Path.Combine(_profile, "save.sv")));
        Assert.Equal("shared", File.ReadAllText(Path.Combine(_profile, "settings.json")));
    }

    [Fact]
    public async Task AnotherRunningInstallationPreventsRemovalOfSharedSaves()
    {
        var exe = Environment.ProcessPath!;
        var other = _game with { GameDirectory = Path.GetDirectoryName(exe)!, ExecutablePath = exe };
        var report = await _deletion.ExecuteAsync(_game, new(SaveDisposition.Move, _target, true), installations: [_game, other]);
        Assert.True(report.Aborted);
        Assert.NotNull(_instances.Get(_game.GameDirectory));
        Assert.True(Directory.Exists(_game.GameDirectory));
        Assert.True(Directory.Exists(_profile));
        Assert.False(Directory.Exists(_target));
    }

    [Fact]
    public async Task UnsafeOrBusyArchiveLeavesInstanceAvailableForRetry()
    {
        AddHistory();
        foreach (var target in new[] { _profile, Path.Combine(_history, "nested"), Path.Combine(_game.GameDirectory, "backup") })
            Assert.True((await _deletion.ExecuteAsync(_game, new(SaveDisposition.Copy, target, true))).Aborted);
        using (_gate.TryEnter())
            Assert.True((await _deletion.ExecuteAsync(_game, new(SaveDisposition.Keep, null, true))).Aborted);
        using (SaveGroupStore.AcquireOperationLock(_profile))
            Assert.True((await _deletion.ExecuteAsync(_game, new(SaveDisposition.Copy, _target, true))).Aborted);
        Assert.NotNull(_instances.Get(_game.GameDirectory));
        Assert.True(Directory.Exists(_game.GameDirectory));
        Assert.False(Directory.Exists(_target));
        Assert.True((await _deletion.ExecuteAsync(_game, new(SaveDisposition.Copy, _target, true))).Success);
        Assert.False(Directory.Exists(_game.GameDirectory));
    }

    [AvaloniaFact]
    public void GroupedDialogExplainsArchiveAndOriginalsAtConfirmation()
    {
        AddHistory();
        var saves = _deletion.ListSaves(_game);
        Assert.Contains(saves, file => file.RelativePath == Path.Combine(Path.GetFileName(_profile), "settings.json"));
        Assert.Contains(saves, file => file.RelativePath == Path.GetRelativePath(Path.GetDirectoryName(_profile)!,
            Path.Combine(_history, SaveGroupStore.DefaultId, "save.sv")));
        var dialog = new DeleteInstanceDialog(_game, saves, _profile, _target);
        try
        {
            dialog.Show();
            Assert.False(dialog.FindControl<RadioButton>("MoveRadio")!.IsVisible);
            var next = dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "下一步"));
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("全部存档组及公共配置", dialog.FindControl<TextBlock>("SummaryText")!.Text);
            Assert.Contains("原件", dialog.FindControl<TextBlock>("SummaryText")!.Text);
        }
        finally { HeadlessWindowHost.Close(dialog); }
    }

    [Fact]
    public async Task LayoutChangedSinceConfirmationLeavesInstanceIntact()
    {
        AddHistory();
        var plan = new InstanceDeletionPlan(SaveDisposition.Copy, _target, true) { ReviewedWithGroups = false };
        Assert.True((await _deletion.ExecuteAsync(_game, plan)).Aborted);
        Assert.True(Directory.Exists(_game.GameDirectory));
        Assert.False(Directory.Exists(_target));
        Assert.NotNull(_instances.Get(_game.GameDirectory));
    }

    [Fact]
    public async Task LinkedArchiveDestinationAndLinkedHistoryAreRejected()
    {
        if (OperatingSystem.IsWindows()) return; // Creating a symbolic link may require elevation.
        AddHistory();
        var link = Path.Combine(_root.FullName, "alias");
        Directory.CreateSymbolicLink(link, _profile);
        Assert.True((await _deletion.ExecuteAsync(_game, new(SaveDisposition.Copy, Path.Combine(link, "backup"), false))).Aborted);
        var retained = Path.Combine(_game.GameDirectory, "linked-save.sv");
        File.WriteAllText(retained, "keep me");
        File.CreateSymbolicLink(Path.Combine(_history, "slot-link"), retained);
        Assert.True((await _deletion.ExecuteAsync(_game, new(SaveDisposition.Keep, null, true))).Aborted);
        Assert.Equal("keep me", File.ReadAllText(retained));
        Assert.True((await _deletion.ExecuteAsync(_game, new(SaveDisposition.Copy, _target, false))).Aborted);
        Assert.NotNull(_instances.Get(_game.GameDirectory));
        Assert.True(File.Exists(Path.Combine(_profile, "save.sv")));
        Assert.False(Directory.Exists(_target));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
