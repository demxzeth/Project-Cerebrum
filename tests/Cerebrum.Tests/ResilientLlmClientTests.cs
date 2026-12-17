using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Llm;
using Xunit;

namespace Cerebrum.Tests;

public sealed class ResilientLlmClientTests
{
    private sealed class RecordingLlmClient : ILlmClient
    {
        private readonly bool _shouldFail;
        public List<bool> CompleteIncludeTools { get; } = [];
        public List<bool> StreamIncludeTools { get; } = [];

        public RecordingLlmClient(bool shouldFail = false)
        {
            _shouldFail = shouldFail;
        }

        public Task<LlmCompletionResult> CompleteChatAsync(
            IReadOnlyList<ChatMessage> messages,
            CancellationToken cancellationToken = default) =>
            CompleteChatAsync(messages, includeTools: false, cancellationToken);

        public Task<LlmCompletionResult> CompleteChatAsync(
            IReadOnlyList<ChatMessage> messages,
            bool includeTools,
            CancellationToken cancellationToken = default)
        {
            CompleteIncludeTools.Add(includeTools);
            if (_shouldFail)
            {
                throw new HttpRequestException("primary failed");
            }

            return Task.FromResult(new LlmCompletionResult("ok"));
        }

        public Task<LlmCompletionResult> StreamChatAsync(
            IReadOnlyList<ChatMessage> messages,
            Action<string> onDelta,
            CancellationToken cancellationToken = default) =>
            StreamChatAsync(messages, onDelta, includeTools: false, cancellationToken);

        public Task<LlmCompletionResult> StreamChatAsync(
            IReadOnlyList<ChatMessage> messages,
            Action<string> onDelta,
            bool includeTools,
            CancellationToken cancellationToken = default)
        {
            StreamIncludeTools.Add(includeTools);
            if (_shouldFail)
            {
                throw new HttpRequestException("primary stream failed");
            }

            onDelta("ok");
            return Task.FromResult(new LlmCompletionResult("ok"));
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task CompleteChatAsync_ForwardsIncludeToolsToPrimaryAndFallback()
    {
        var primary = new RecordingLlmClient(shouldFail: true);
        var fallback = new RecordingLlmClient(shouldFail: false);
        var config = new CerebrumConfig
        {
            EnableFallbackProvider = true
        };

        using var client = new ResilientLlmClient(
            primary,
            config,
            fallback,
            delayAsync: (_, _) => Task.CompletedTask);

        LlmCompletionResult result = await client.CompleteChatAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            includeTools: true);

        Assert.Equal("ok", result.Content);
        Assert.NotEmpty(primary.CompleteIncludeTools);
        Assert.All(primary.CompleteIncludeTools, Assert.True);
        Assert.Equal([true], fallback.CompleteIncludeTools);
    }

    [Fact]
    public async Task StreamChatAsync_ForwardsIncludeToolsToPrimaryAndFallback()
    {
        var primary = new RecordingLlmClient(shouldFail: true);
        var fallback = new RecordingLlmClient(shouldFail: false);
        var config = new CerebrumConfig
        {
            EnableFallbackProvider = true
        };

        using var client = new ResilientLlmClient(
            primary,
            config,
            fallback,
            delayAsync: (_, _) => Task.CompletedTask);

        var chunks = new List<string>();
        LlmCompletionResult result = await client.StreamChatAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            chunks.Add,
            includeTools: true);

        Assert.Equal("ok", result.Content);
        Assert.Equal(["ok"], chunks);
        Assert.NotEmpty(primary.StreamIncludeTools);
        Assert.All(primary.StreamIncludeTools, Assert.True);
        Assert.Equal([true], fallback.StreamIncludeTools);
    }
}
