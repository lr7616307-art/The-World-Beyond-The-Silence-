using Avalonia;
using Libation.Mobile.Core;
using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class TelegramMessageRowTests
{
    private static TelegramMessageRow Create(long id, bool outgoing, string sender, bool showSender)
        => new(new TelegramChatMessage(
            id,
            new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero).AddMinutes(id),
            outgoing,
            sender,
            "Message " + id,
            null), showSender);

    [Fact]
    public void IncomingGroupShowsSenderOnlyOnFirstBubbleAndJoinsCorners()
    {
        var first = Create(1, outgoing:false, sender:"Alice", showSender:true);
        var second = Create(2, outgoing:false, sender:"Alice", showSender:true);

        first.SetGrouping(groupedWithPrevious:false, groupedWithNext:true);
        second.SetGrouping(groupedWithPrevious:true, groupedWithNext:false);

        Assert.True(first.HasSender);
        Assert.False(second.HasSender);
        Assert.Equal(new CornerRadius(16, 16, 16, 16), first.BubbleCorners);
        Assert.Equal(new CornerRadius(4, 16, 16, 4), second.BubbleCorners);
    }

    [Fact]
    public void OutgoingGroupJoinsRightSideAndLeavesTailOnLastBubble()
    {
        var first = Create(1, outgoing:true, sender:"", showSender:true);
        var second = Create(2, outgoing:true, sender:"", showSender:true);

        first.SetGrouping(groupedWithPrevious:false, groupedWithNext:true);
        second.SetGrouping(groupedWithPrevious:true, groupedWithNext:false);

        Assert.Equal(new CornerRadius(16, 16, 16, 16), first.BubbleCorners);
        Assert.Equal(new CornerRadius(16, 4, 4, 16), second.BubbleCorners);
    }

    [Fact]
    public void DeliveryStatusAppearsBesideTimeAndCanReturnToNormal()
    {
        var row = Create(1, outgoing:true, sender:"", showSender:false);
        var notifications = new List<string?>();
        row.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        Assert.Equal(row.Time, row.MetaLine);

        row.SetDeliveryStatus("Sending…");
        Assert.Equal($"{row.Time} · Sending…", row.MetaLine);
        Assert.Contains(nameof(TelegramMessageRow.MetaLine), notifications);

        row.SetDeliveryStatus(string.Empty);
        Assert.Equal(row.Time, row.MetaLine);
    }

    [Fact]
    public void ReplyPreviewCanResolveAfterReferencedMessageLoads()
    {
        var reply = new TelegramMessageRow(
            new TelegramChatMessage(12, DateTimeOffset.UtcNow, true, "", "A reply", null, ReplyToId: 11),
            false,
            "Message",
            "Reply");
        var notifications = new List<string?>();
        reply.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        Assert.True(reply.HasReply);
        Assert.Equal("Reply", reply.ReplyTitle);
        Assert.Equal("Message", reply.ReplyText);

        reply.SetReplyPreview("Alice", "The original message");

        Assert.Equal("Alice", reply.ReplyTitle);
        Assert.Equal("The original message", reply.ReplyText);
        Assert.Contains(nameof(TelegramMessageRow.ReplyTitle), notifications);
        Assert.Contains(nameof(TelegramMessageRow.ReplyText), notifications);
    }

    [Fact]
    public void ReplyPreviewCanUpdateWhenASecondHistoryPageArrives()
    {
        var reply = new TelegramMessageRow(
            new TelegramChatMessage(12, DateTimeOffset.UtcNow, true, "", "A reply", null, ReplyToId: 11),
            false);
        var notifications = new List<string?>();
        reply.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        reply.SetReplyPreview("You", "Earlier message");

        Assert.True(reply.HasReply);
        Assert.Equal("You", reply.ReplyTitle);
        Assert.Equal("Earlier message", reply.ReplyText);
        Assert.Contains(nameof(TelegramMessageRow.HasReply), notifications);
    }

    [Fact]
    public void StandaloneMessagesKeepTheirOriginalTailCorners()
    {
        var incoming = Create(1, outgoing:false, sender:"Alice", showSender:true);
        var outgoing = Create(2, outgoing:true, sender:"", showSender:false);

        incoming.SetGrouping(false, false);
        outgoing.SetGrouping(false, false);

        Assert.True(incoming.HasSender);
        Assert.Equal(new CornerRadius(16, 16, 16, 4), incoming.BubbleCorners);
        Assert.Equal(new CornerRadius(16, 16, 4, 16), outgoing.BubbleCorners);
    }
}
