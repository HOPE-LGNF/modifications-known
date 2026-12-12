using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Diagnostics;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using ModificationsKnown.App.Views;

namespace ModificationsKnown.App.Tests;

public class ToolTipTests
{
    [AvaloniaFact]
    public void Tip_follows_the_pointer_within_one_target()
    {
        var target = Target();
        var window = HeadlessWindowHost.Show(target);
        try
        {
            Move(window, 40, 40);
            Assert.True(ToolTip.GetIsOpen(target));
            var tip = Assert.IsType<ToolTip>(target.GetValue(ToolTipDiagnostics.ToolTipProperty));
            var start = tip.PointToScreen(default);
            Move(window, 160, 80);
            Assert.Equal(new PixelVector(120, 40), tip.PointToScreen(default) - start);

            // A fast downward move can cross the old popup before it has moved.
            var insideOldTip = window.PointToClient(tip.PointToScreen(new Point(5, 5)));
            Move(window, insideOldTip.X, insideOldTip.Y);
            Assert.Equal(start + new PixelVector((int)insideOldTip.X - 40, (int)insideOldTip.Y - 40), tip.PointToScreen(default));
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public async Task Scroll_dismisses_tip_until_the_pointer_moves()
    {
        var target = Target();
        target.Height = 1500;
        var scroll = new ScrollViewer { Content = target };
        var window = HeadlessWindowHost.Show(scroll);
        try
        {
            Move(window, 40, 40);
            Assert.True(ToolTip.GetIsOpen(target));
            window.MouseWheel(new Point(40, 40), new Vector(0, -1));
            Dispatcher.UIThread.RunJobs();
            Assert.True(scroll.Offset.Y > 0);
            Move(window, 40, 40);
            await Task.Delay(200);
            Assert.False(ToolTip.GetIsOpen(target));
            Move(window, 41, 40);
            Assert.True(ToolTip.GetIsOpen(target));
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public async Task Scroll_cancels_pending_hover_even_when_a_different_target_slides_under_it()
    {
        var first = Target();
        first.Height = 120;
        ToolTip.SetShowDelay(first, 60);
        var next = Target();
        next.Height = 1000;
        var scroll = new ScrollViewer { Content = new StackPanel { Children = { first, next } } };
        var window = HeadlessWindowHost.Show(scroll);
        try
        {
            Move(window, 40, 40);
            Assert.False(ToolTip.GetIsOpen(first));
            scroll.Offset = new Vector(0, 120);
            Move(window, 40, 40);
            await Task.Delay(150);
            Assert.False(ToolTip.GetIsOpen(first));
            Assert.False(ToolTip.GetIsOpen(next));
            Move(window, 41, 40);
            Assert.True(ToolTip.GetIsOpen(next));
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public void Disabled_button_opts_in_and_fast_switch_cancels_the_previous_fade()
    {
        var button = new Button { Content = "Disabled", Width = 300, Height = 100, IsEnabled = false };
        ToolTip.SetTip(button, "Cannot remove the default group");
        ToolTip.SetShowDelay(button, 0);
        var next = Target();
        next.Height = 100;
        ToolTip.SetShowDelay(next, 1000);
        var window = HeadlessWindowHost.Show(new StackPanel { Children = { button, next } });
        try
        {
            Move(window, 40, 40);
            Assert.False(ToolTip.GetIsOpen(button));
            ToolTip.SetShowOnDisabled(button, true);
            Move(window, 50, 40);
            Assert.True(ToolTip.GetIsOpen(button));
            Move(window, 40, 300);
            Move(window, 40, 140);
            Assert.False(ToolTip.GetIsOpen(button));
            Assert.True(ToolTip.GetIsOpen(next));
        }
        finally { HeadlessWindowHost.Close(window); }
        Assert.False(ToolTip.GetIsOpen(next));
    }

    [AvaloniaFact]
    public void InfoHint_supports_keyboard_and_live_text_and_dismisses_when_page_hides()
    {
        var hint = new InfoHint { Text = "Hint", Label = "Why?" };
        var page = new StackPanel { Children = { hint } };
        var host = new TabPageHost { EnableAnimations = false, Children = { page } };
        var window = HeadlessWindowHost.Show(host);
        try
        {
            Assert.True(hint.Focus(NavigationMethod.Tab));
            Assert.True(ToolTip.GetIsOpen(hint));
            var tip = Assert.IsType<ToolTip>(hint.GetValue(ToolTipDiagnostics.ToolTipProperty));
            Assert.Null(tip.Transitions);
            Assert.Equal(1, tip.Opacity);
            hint.Text = "Updated";
            Assert.Equal("Updated", tip.Content);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.False(ToolTip.GetIsOpen(hint));
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Assert.True(ToolTip.GetIsOpen(hint));
            page.IsVisible = false;
            Assert.False(ToolTip.GetIsOpen(hint));
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public async Task Hint_fades_on_hover_and_exit_then_closes()
    {
        var hint = new InfoHint { Text = "More information", Width = 16, Height = 16 };
        var window = HeadlessWindowHost.Show(hint);
        try
        {
            var center = hint.TranslatePoint(new Point(8, 8), window)!.Value;
            Move(window, center.X, center.Y);
            var tip = Assert.IsType<ToolTip>(hint.GetValue(ToolTipDiagnostics.ToolTipProperty));
            bool animated = !OperatingSystem.IsWindows() || tip.Transitions != null;
            if (animated)
            {
                Assert.NotNull(tip.Transitions);
                Assert.True(tip.Opacity < 1);
                await Task.Delay(180);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                Assert.Equal(1, tip.Opacity);
            }
            Move(window, 0, 0);
            if (animated)
            {
                Assert.True(ToolTip.GetIsOpen(hint));
                Assert.True(tip.Opacity > 0);
                await Task.Delay(180);
            }
            Assert.False(ToolTip.GetIsOpen(hint));
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public void Menu_flyout_uses_its_own_coordinate_space_and_closes_its_tip()
    {
        var item = new MenuItem { Header = "Open folder", Width = 280 };
        ToolTip.SetTip(item, "/path");
        ToolTip.SetShowDelay(item, 0);
        var menu = new MenuFlyout { Items = { item } };
        var button = new Button { Flyout = menu, Content = "More" };
        var window = HeadlessWindowHost.Show(button);
        try
        {
            menu.ShowAt(button);
            Dispatcher.UIThread.RunJobs();
            var root = TopLevel.GetTopLevel(item)!;
            var start = item.TranslatePoint(new Point(30, 10), root)!.Value;
            root.MouseMove(start);
            Dispatcher.UIThread.RunJobs();
            Assert.True(ToolTip.GetIsOpen(item));
            var tip = Assert.IsType<ToolTip>(item.GetValue(ToolTipDiagnostics.ToolTipProperty));
            var position = tip.PointToScreen(default);
            root.MouseMove(start + new Vector(40, 0));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new PixelVector(40, 0), tip.PointToScreen(default) - position);
            menu.Hide();
            Assert.False(ToolTip.GetIsOpen(item));
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    [AvaloniaFact]
    public void Deactivation_closes_tip_immediately()
    {
        var target = Target();
        var window = HeadlessWindowHost.Show(target);
        try
        {
            Move(window, 40, 40);
            Assert.True(ToolTip.GetIsOpen(target));
            window.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsActive);
            Assert.False(ToolTip.GetIsOpen(target));
        }
        finally { HeadlessWindowHost.Close(window); }
    }

    private static Border Target()
    {
        var target = new Border { Background = Brushes.Green };
        ToolTip.SetTip(target, "Tooltip");
        ToolTip.SetShowDelay(target, 0);
        return target;
    }

    private static void Move(Window window, double x, double y)
    {
        window.MouseMove(new Point(x, y));
        Dispatcher.UIThread.RunJobs();
    }
}
