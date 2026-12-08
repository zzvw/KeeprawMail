using KeeprawMail.Core.Imap;
using KeeprawMail.Core.Layout;

namespace KeeprawMail.Core.Tests.Layout;

public class PaneLayoutTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("264;392;0")]
    [InlineData("264;392;yes;0")]
    [InlineData("NaN;392;0;0")]
    public void Parse_falls_back_to_default_for_missing_or_unreadable_value(string? text)
    {
        Assert.Equal(PaneLayout.Default, PaneLayout.Parse(text));
    }

    [Fact]
    public void Serialize_then_parse_round_trips()
    {
        var layout = new PaneLayout(301.5, 480, true, false);
        Assert.Equal("301.5;480;1;0", layout.Serialize());
        Assert.Equal(layout, PaneLayout.Parse(layout.Serialize()));
    }

    [Fact]
    public void Parse_pulls_out_of_range_widths_back_into_range()
    {
        var layout = PaneLayout.Parse("5;99999;0;1");
        Assert.Equal(PaneLayout.NavMinWidth, layout.NavWidth);
        Assert.Equal(PaneLayout.ListMaxWidth, layout.ListWidth);
        Assert.True(layout.ListCollapsed);
    }

    [Fact]
    public void Dragging_moves_width_and_stops_at_limits()
    {
        var layout = PaneLayout.Default.DragNav(30).DragList(-50);
        Assert.Equal(294, layout.NavWidth);
        Assert.Equal(342, layout.ListWidth);

        Assert.Equal(PaneLayout.NavMaxWidth, layout.DragNav(5000).NavWidth);
        Assert.Equal(PaneLayout.NavMinWidth, layout.DragNav(-5000).NavWidth);
        Assert.Equal(PaneLayout.ListMaxWidth, layout.DragList(5000).ListWidth);
        Assert.Equal(PaneLayout.ListMinWidth, layout.DragList(-5000).ListWidth);
    }

    [Fact]
    public void Collapsed_panes_use_compact_or_zero_width_and_keep_saved_width()
    {
        var layout = PaneLayout.Default with { NavCollapsed = true, ListCollapsed = true };
        Assert.Equal(PaneLayout.NavCompactWidth, layout.EffectiveNavWidth);
        Assert.Equal(0, layout.EffectiveListWidth);

        // 折叠时拖动不改宽度；展开后回到折叠前的宽度
        Assert.Equal(layout, layout.DragNav(40).DragList(40));
        var expanded = layout with { NavCollapsed = false, ListCollapsed = false };
        Assert.Equal(PaneLayout.Default.NavWidth, expanded.EffectiveNavWidth);
        Assert.Equal(PaneLayout.Default.ListWidth, expanded.EffectiveListWidth);
    }
}

public class MailboxIconTests
{
    [Theory]
    [InlineData(RemoteMailboxRole.Inbox, MailboxIcon.Inbox)]
    [InlineData(RemoteMailboxRole.Sent, MailboxIcon.Sent)]
    [InlineData(RemoteMailboxRole.Drafts, MailboxIcon.Drafts)]
    [InlineData(RemoteMailboxRole.Trash, MailboxIcon.Trash)]
    [InlineData(RemoteMailboxRole.Junk, MailboxIcon.Junk)]
    [InlineData(RemoteMailboxRole.Archive, MailboxIcon.Archive)]
    [InlineData(RemoteMailboxRole.None, MailboxIcon.Folder)]
    public void GlyphFor_picks_icon_from_mailbox_role(RemoteMailboxRole role, string expected)
    {
        Assert.Equal(expected, MailboxIcon.GlyphFor(role));
    }
}
