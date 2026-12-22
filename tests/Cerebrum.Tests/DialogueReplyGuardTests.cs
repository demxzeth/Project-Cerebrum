using Cerebrum.Core.Contracts;
using Cerebrum.Core.Llm;
using Xunit;

namespace Cerebrum.Tests;

public sealed class DialogueReplyGuardTests
{
    [Fact]
    public void ResolveFinalReply_ReturnsParsedVisibleWhenNoFailureAfterStream()
    {
        string result = DialogueReplyGuard.ResolveFinalReply(
            parsedVisibleReply: "  Привет, староста!  ",
            lastValidStreamedPreview: "Привет...",
            hadToolCalls: false,
            failedAfterStream: false,
            fallbackReply: "fallback");

        Assert.Equal("Привет, староста!", result);
    }

    [Fact]
    public void ResolveFinalReply_PreservesStreamedPreviewWhenEmptyAfterStreamWithoutToolCalls()
    {
        string result = DialogueReplyGuard.ResolveFinalReply(
            parsedVisibleReply: "   ",
            lastValidStreamedPreview: "  Хороший сегодня день.  ",
            hadToolCalls: false,
            failedAfterStream: false,
            fallbackReply: "fallback");

        Assert.Equal("Хороший сегодня день.", result);
    }

    [Fact]
    public void ResolveFinalReply_PreservesStreamedPreviewWhenFailedAfterStream()
    {
        string result = DialogueReplyGuard.ResolveFinalReply(
            parsedVisibleReply: "ignored partial",
            lastValidStreamedPreview: "Я слышал про волков у реки.",
            hadToolCalls: true,
            failedAfterStream: true,
            fallbackReply: "fallback");

        Assert.Equal("Я слышал про волков у реки.", result);
    }

    [Fact]
    public void ResolveFinalReply_ReturnsEmptyWhenHadToolCallsAndNoText()
    {
        string result = DialogueReplyGuard.ResolveFinalReply(
            parsedVisibleReply: string.Empty,
            lastValidStreamedPreview: null,
            hadToolCalls: true,
            failedAfterStream: false,
            fallbackReply: "fallback");

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void ResolveFinalReply_ReturnsFallbackWhenNothingReceivedAndNoToolCalls()
    {
        string result = DialogueReplyGuard.ResolveFinalReply(
            parsedVisibleReply: null,
            lastValidStreamedPreview: "   ",
            hadToolCalls: false,
            failedAfterStream: false,
            fallbackReply: "fallback");

        Assert.Equal("fallback", result);
    }
}
