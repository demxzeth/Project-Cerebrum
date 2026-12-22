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

    [Fact]
    public async Task CompleteChatAsync_WhenCancelled_DoesNotTryFallbackModels()
    {
        using var cts = new CancellationTokenSource();
        var fallbackModelsTried = new List<string>();
        var primary = new CancellingLlmClient(cts);
        var config = new CerebrumConfig
        {
            Model = "primary-model",
            MaxRetries = 0,
            FallbackModels = ["fallback-1", "fallback-2"]
        };

        using var client = new ResilientLlmClient(
            primary,
            config,
            delayAsync: (_, _) => Task.CompletedTask,
            modelClientFactory: model =>
            {
                fallbackModelsTried.Add(model);
                return new RecordingLlmClient(shouldFail: false);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.CompleteChatAsync([new ChatMessage(ChatRole.User, "hi")], cts.Token));

        Assert.Empty(fallbackModelsTried);
    }

    [Fact]
    public async Task StreamChatAsync_FallsBackToFallbackModelsBeforeFirstChunk()
    {
        var primary = new RecordingLlmClient(shouldFail: true);
        var triedModels = new List<string>();
        var config = new CerebrumConfig
        {
            Model = "primary-model",
            MaxRetries = 0,
            FallbackModels = ["fallback-bad", "fallback-good"]
        };

        using var client = new ResilientLlmClient(
            primary,
            config,
            delayAsync: (_, _) => Task.CompletedTask,
            modelClientFactory: model =>
            {
                triedModels.Add(model);
                return new RecordingLlmClient(shouldFail: model == "fallback-bad");
            });

        var chunks = new List<string>();
        LlmCompletionResult result = await client.StreamChatAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            chunks.Add);

        Assert.Equal("ok", result.Content);
        Assert.True(result.UsedFallback);
        Assert.Contains("fallback-good", result.ProviderUsed);
        Assert.Equal(["fallback-bad", "fallback-good"], triedModels);
        Assert.Equal(["ok"], chunks);
    }

    private sealed class CancellingLlmClient : ILlmClient
    {
        private readonly CancellationTokenSource _cts;

        public CancellingLlmClient(CancellationTokenSource cts) => _cts = cts;

        public Task<LlmCompletionResult> CompleteChatAsync(
            IReadOnlyList<ChatMessage> messages,
            CancellationToken cancellationToken = default) =>
            CompleteChatAsync(messages, includeTools: false, cancellationToken);

        public Task<LlmCompletionResult> CompleteChatAsync(
            IReadOnlyList<ChatMessage> messages,
            bool includeTools,
            CancellationToken cancellationToken = default)
        {
            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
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
            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
        }

        public void Dispose()
        {
        }
    }
}
