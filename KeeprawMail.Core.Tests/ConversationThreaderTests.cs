using KeeprawMail.Core.Conversations;

namespace KeeprawMail.Core.Tests;

public class ConversationThreaderTests
{
    private sealed record Mail(string Name, string MessageId = "", string InReplyTo = "", string References = "", int Day = 1);

    private static IReadOnlyList<ConversationGroup<Mail>> Group(IEnumerable<Mail> mails) =>
        ConversationThreader.Group(mails, x => x.MessageId, x => x.InReplyTo, x => x.References, x => new DateTimeOffset(2026, 1, x.Day, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void ReferencesChain_GroupsTransitiveReplies_AndNewestIsRepresentative()
    {
        var groups = Group(new[]
        {
            new Mail("original", "a@x", Day: 1),
            new Mail("reply", "b@x", InReplyTo: "a@x", References: "a@x", Day: 2),
            new Mail("nested", "c@x", InReplyTo: "b@x", References: "a@x b@x", Day: 3),
            new Mail("other", "z@x", Day: 4),
        });

        Assert.Equal(2, groups.Count);
        var thread = Assert.Single(groups, g => g.Count == 3);
        Assert.Equal("nested", thread.Representative.Name);
        Assert.Equal(new[] { "original", "reply", "nested" }, thread.Messages.Select(x => x.Name).ToArray());
    }

    [Fact]
    public void NormalizesAngleBracketsWhitespaceAndCase()
    {
        var groups = Group(new[]
        {
            new Mail("original", "<A@X>", Day: 1),
            new Mail("reply", "b@x", InReplyTo: " <a@x> ", References: "\t<A@X>\r\n", Day: 2),
        });

        var thread = Assert.Single(groups);
        Assert.Equal(2, thread.Count);
    }

    [Fact]
    public void MessagesWithoutSharedIdentifiers_StaySeparate_EvenWithSimilarSubjects()
    {
        var groups = Group(new[]
        {
            new Mail("one", "one@x", Day: 1),
            new Mail("two", "two@x", Day: 2),
            new Mail("unknown-one", Day: 3),
            new Mail("unknown-two", Day: 4),
        });

        Assert.Equal(4, groups.Count);
        Assert.All(groups, g => Assert.Equal(1, g.Count));
    }

    [Fact]
    public void ReferencesOnly_CanConnectReply_WhenInReplyToMissing()
    {
        var groups = Group(new[]
        {
            new Mail("original", "a@x", Day: 1),
            new Mail("reply", "b@x", References: "<a@x>", Day: 2),
        });

        Assert.Single(groups);
        Assert.Equal(2, groups[0].Count);
    }
}
