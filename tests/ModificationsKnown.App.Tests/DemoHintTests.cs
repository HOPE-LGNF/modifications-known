using ModificationsKnown.App.ViewModels;
using ModificationsKnown.Core.Nexus;

namespace ModificationsKnown.App.Tests;

public sealed class DemoHintTests
{
    [Theory]
    [InlineData(true, true, "Demo 提示", "最近更新在正式版发布（2026-11-09）之前，且作者提及 Demo，大概率仅限 Demo 版本使用，请阅读原文确认。")]
    [InlineData(true, false, "可能 Demo", "最近更新在正式版发布（2026-11-09）之前，可能仅适配 Demo 版本，请查看作者说明。")]
    [InlineData(false, true, "作者提及 Demo", "作者提及了 Demo，可能仅支持 Demo 版本，但此推测不绝对，请阅读原文确认。")]
    public void Card_and_details_share_the_requested_hint(bool beforeRelease, bool mentionsDemo, string label, string tooltip)
    {
        var updated = new DateTimeOffset(2026, 11, beforeRelease ? 7 : 11, 12, 0, 0, TimeSpan.Zero);
        var summary = new NexusModSummary("1", "1", "mod", null, null, "author", null, null, 0, 0, 0, updated, false, true);
        var card = new ModCardViewModel(summary) { DescriptionMentionsDemo = mentionsDemo };
        Assert.True(card.ShowDemoHint);
        Assert.Equal(label, card.DemoHintLabel);
        Assert.Equal(tooltip, card.DemoHintTooltip);
    }
}
