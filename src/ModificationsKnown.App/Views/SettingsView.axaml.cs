using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;

namespace ModificationsKnown.App.Views;

public partial class SettingsView : UserControl
{
    // PageHost has 24 DIPs of margin on each side of the window.
    private const double NavigationBreakpoint = 1020 - 2 * 24;
    private readonly (Button Link, Border Section)[] _sections;
    private (Border Section, double Offset)? _navigationTarget;
    private SettingsViewModel? _viewModel;

    public SettingsView()
    {
        InitializeComponent();
        _sections =
        [
            (NavVersions, VersionsSection), (NavNexus, NexusSection), (NavNxm, NxmSection),
            (NavSaveCards, SaveCardsSection), (NavBehavior, BehaviorSection), (NavUpdates, UpdatesSection)
        ];
        foreach (var (link, section) in _sections)
        {
            section.Focusable = true;
            section.IsTabStop = false;
            link.Click += (_, _) =>
            {
                section.Focus();
                ScrollToSection(section);
            };
        }

        SizeChanged += (_, e) => SectionNav.IsVisible = e.NewSize.Width > NavigationBreakpoint;
        SettingsScroll.ScrollChanged += (_, _) => UpdateActiveSection();
        ResetDomainButton.Click += (_, _) => NexusDomainInput.Focus();
    }

    private void ScrollToSection(Border section)
    {
        SmoothWheel.Stop(SettingsScroll);
        var offset = Math.Min(section.Bounds.Y, SettingsScroll.ScrollBarMaximum.Y);
        _navigationTarget = (section, offset);
        SettingsScroll.Offset = new Vector(0, offset);
        UpdateActiveSection();
    }

    private void UpdateActiveSection()
    {
        var offset = SettingsScroll.Offset.Y;
        var maximum = SettingsScroll.ScrollBarMaximum.Y;
        // Several links can land at the same bottom offset. Keep the clicked one until the reader scrolls.
        if (_navigationTarget is { } target && Math.Abs(offset - target.Offset) > 1)
            _navigationTarget = null;

        var current = _navigationTarget?.Section ?? (maximum > 0 && offset >= maximum - 2
            ? UpdatesSection
            : _sections.LastOrDefault(item => item.Section.Bounds.Y <= offset + 32).Section ?? VersionsSection);
        foreach (var (link, section) in _sections)
            link.Classes.Set("active", section == current);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as SettingsViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            ScheduleFocus();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.FocusRequest))
            ScheduleFocus();
    }

    private void ScheduleFocus() =>
        Dispatcher.UIThread.Post(ApplyFocus, DispatcherPriority.Loaded);

    private void ApplyFocus()
    {
        if (_viewModel is null || !IsEffectivelyVisible || VisualRoot is null) return;

        switch (_viewModel.RequestedFocus)
        {
            case "save-cards":
                ScrollToSection(SaveCardsSection);
                break;
            case "nxm":
                ScrollToSection(NxmSection);
                break;
            case "bepinex":
                var button = VersionsList
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .FirstOrDefault(candidate => candidate.IsEffectivelyVisible &&
                        candidate.DataContext is GameVersionRow { IsHighlighted: true } && candidate.Flyout is not null);
                if (button is not null)
                {
                    SmoothWheel.Stop(SettingsScroll);
                    _navigationTarget = null;
                    button.BringIntoView();
                }
                break;
        }
    }

    private void OnAliasKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: GameVersionRow row }) return;

        if (e.Key == Key.Enter)
        {
            if (row.SaveAliasCommand.CanExecute(null))
                row.SaveAliasCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            row.ResetAlias();
            e.Handled = true;
        }
    }
}
