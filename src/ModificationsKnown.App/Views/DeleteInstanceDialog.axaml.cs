using ModificationsKnown.App.Presentation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Games;

namespace ModificationsKnown.App.Views;

public partial class DeleteInstanceDialog : DialogWindow
{
    private readonly GameInstallation _installation;
    private readonly bool _grouped;
    private readonly string _profileDirectory;
    private string _knownTarget;
    private InstanceDeletionPlan? _reviewedPlan;
    private DispatcherTimer? _confirmTimer;
    private int _confirmSeconds;

    public DeleteInstanceDialog()
        : this(
            new GameInstallation(
                new GameProfile("placeholder", "版本", "CU", GameEdition.Full, "0", "scavprototype", "CasualtiesUnknown_Data"),
                string.Empty,
                null,
                false,
                false),
            [],
            string.Empty,
            string.Empty)
    {
    }

    public DeleteInstanceDialog(
        GameInstallation installation,
        IReadOnlyList<InstanceSaveFile> saves,
        string profileDirectory,
        string suggestedTarget)
    {
        _installation = installation;
        _grouped = !string.IsNullOrEmpty(profileDirectory) && InstanceDeletionService.HasGroupStorage(profileDirectory);
        _profileDirectory = profileDirectory;
        InitializeComponent();

        PrivateTextExtension.Set(InstanceLabel, TextBlock.TextProperty, installation.DisplayLabel);
        PrivateTextExtension.Set(InstancePath, TextBlock.TextProperty, installation.GameDirectory);
        _knownTarget = suggestedTarget;
        TargetBox.RawText = suggestedTarget;
        SaveList.ItemsSource = saves;
        if (_grouped)
        {
            SaveScope.Text = "此实例使用存档组。完整归档包含活动组、历史组、组目录信息和公共配置，校验成功后两个原目录都保留。";
            CopyRadio.Content = "完整归档到指定目录（保留原件）";
            MoveRadio.IsVisible = false;
            KeepRadio.Content = "全部保持原位";
        }
        SaveCountLabel.Text = saves.Count == 0 ? "未找到存档或配置文件。" : $"存档和配置文件（{saves.Count}）";
        SteamWarning.IsVisible = installation.GameDirectory.Contains(
            "steamapps",
            StringComparison.OrdinalIgnoreCase);

        KeyDown += OnWindowKeyDown;
        Opened += (_, _) => CopyRadio.Focus();
    }

    private SaveDisposition Disposition => KeepRadio.IsChecked == true
        ? SaveDisposition.Keep
        : MoveRadio.IsChecked == true
            ? SaveDisposition.Move
            : SaveDisposition.Copy;

    private void OnSaveModeChanged(object? sender, RoutedEventArgs e)
    {
        if (TargetRow is null || sender is not RadioButton radio) return;

        // Use the radio that raised the event: while switching groups the old
        // radio can still report IsChecked=true, which previously disabled the
        // target row even after choosing Copy/Move.
        var keep = ReferenceEquals(radio, KeepRadio);
        TargetRow.IsEnabled = !keep;
        BrowseButton.IsEnabled = !keep;
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择存档保存目录",
            AllowMultiple = false
        });

        if (folders.Count > 0)
        {
            _knownTarget = folders[0].Path.LocalPath;
            TargetBox.RawText = _knownTarget;
        }
    }

    private void OnNextClick(object? sender, RoutedEventArgs e)
    {
        StepOneError.IsVisible = false;
        var disposition = Disposition;
        var target = TargetBox.RawText?.Trim() ?? string.Empty;

        if (disposition is SaveDisposition.Copy or SaveDisposition.Move)
        {
            if (target.Length == 0)
            {
                ShowError(StepOneError, "请选择存档目录，或改为“保持原位”。");
                return;
            }

            if (target != _knownTarget && target.Contains("***", StringComparison.Ordinal))
            {
                ShowError(StepOneError, "请输入实际目录，或用“选择目录”指定位置。复制来的 *** 无法确定用户名。");
                return;
            }

        }

        _reviewedPlan = new InstanceDeletionPlan(disposition,
            disposition == SaveDisposition.Keep ? null : target, DeleteFolderCheck.IsChecked == true) { ReviewedWithGroups = _grouped };
        try
        {
            InstanceDeletionService.ValidateLocations(_profileDirectory, _installation.GameDirectory, _reviewedPlan);
        }
        catch (Exception exception)
        {
            ShowError(StepOneError, exception.Message);
            return;
        }
        PrivateTextExtension.Set(SummaryText, TextBlock.TextProperty, BuildSummary(disposition, target));
        StepOnePanel.IsVisible = false;
        StepTwoPanel.IsVisible = true;
        StartConfirmCountdown();
    }

    private string BuildSummary(SaveDisposition disposition, string target)
    {
        var lines = new List<string>
        {
            $"版本：{_installation.DisplayLabel}",
            $"目录：{_installation.GameDirectory}",
            string.Empty,
            "将删除的 MK 记录：",
            "  · 版本别名与实例记录（若保留 Steam 安装目录，重新探测 Steam 库可再次添加）",
            "  · 该实例的 Mod 组快照",
            "  · 该实例的 Nexus 手动关联与安装来源记录",
            string.Empty,
            "存档："
        };

        switch (disposition)
        {
            case SaveDisposition.Copy when _grouped:
                lines.Add($"  · 全部存档组及公共配置将归档到 {target}");
                lines.Add("  · 校验归档后保留活动目录及历史组目录原件");
                break;
            case SaveDisposition.Copy:
                lines.Add($"  · 复制到 {target}");
                lines.Add("  · 复制完成后删除 MK 托管存档目录");
                break;
            case SaveDisposition.Move:
                lines.Add($"  · 移动到 {target}");
                break;
            default:
                lines.Add(_grouped ? "  · 活动组、历史组及公共配置全部保持原位" : "  · 存档及公共配置保持原位");
                break;
        }

        lines.Add(string.Empty);
        lines.Add("实例文件夹：");
        lines.Add(DeleteFolderCheck.IsChecked == true
            ? $"  · 删除 {_installation.GameDirectory}"
            : $"  · 保留 {_installation.GameDirectory}");

        return string.Join(Environment.NewLine, lines);
    }

    private void OnBackClick(object? sender, RoutedEventArgs e)
    {
        StopConfirmCountdown();
        StepTwoPanel.IsVisible = false;
        StepOnePanel.IsVisible = true;
    }

    /// <summary>Force a five-second pause on the destructive button so the
    /// final step cannot be confirmed with a double-click reflex.</summary>
    private void StartConfirmCountdown()
    {
        StopConfirmCountdown();
        _confirmSeconds = 5;
        ConfirmDeleteButton.IsEnabled = false;
        ConfirmDeleteButton.Content = $"确认删除（{_confirmSeconds}）";

        _confirmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _confirmTimer.Tick += (_, _) =>
        {
            _confirmSeconds--;
            if (_confirmSeconds > 0)
            {
                ConfirmDeleteButton.Content = $"确认删除（{_confirmSeconds}）";
                return;
            }

            StopConfirmCountdown();
            ConfirmDeleteButton.IsEnabled = true;
            ConfirmDeleteButton.Content = "确认删除";
        };
        _confirmTimer.Start();
    }

    private void StopConfirmCountdown()
    {
        _confirmTimer?.Stop();
        _confirmTimer = null;
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => Close(_reviewedPlan);

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        StopConfirmCountdown();
        Close(null);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (StepTwoPanel.IsVisible)
        {
            StopConfirmCountdown();
            StepTwoPanel.IsVisible = false;
            StepOnePanel.IsVisible = true;
            e.Handled = true;
            return;
        }

        Close(null);
    }

    private static void ShowError(TextBlock target, string message)
    {
        PrivateTextExtension.Set(target, TextBlock.TextProperty, message);
        target.IsVisible = true;
    }

}
