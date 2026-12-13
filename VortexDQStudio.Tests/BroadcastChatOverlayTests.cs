using VortexDQStudio.Services;

namespace VortexDQStudio.Tests;

public sealed class BroadcastChatOverlayTests
{
    [Fact]
    public void FormatMessagesKeepsOnlyRecentMessagesAndRemovesLineBreaks()
    {
        var messages = Enumerable.Range(1, 8)
            .Select(index => new BroadcastChatLine("Guest", $"message {index}\nignored line", DateTimeOffset.UtcNow));

        var result = BroadcastChatOverlayService.FormatMessages(messages);

        Assert.Equal(
            string.Join(Environment.NewLine, Enumerable.Range(3, 6).Select(index => $"Guest: message {index} ignored line")),
            result);
    }

    [Fact]
    public void FormatMessagesTruncatesLongLines()
    {
        var result = BroadcastChatOverlayService.FormatMessages(
            [new BroadcastChatLine("Guest", new string('x', 200), DateTimeOffset.UtcNow)]);

        Assert.Equal(140, result.Length);
        Assert.EndsWith("...", result, StringComparison.Ordinal);
    }
}
