using System.Net;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Llm;
using Xunit;

namespace Cerebrum.Tests;

public sealed class AntigravityCliTransportTests
{
    [Theory]
    [InlineData(null, "gemini-3.8-flash-high")]
    [InlineData("", "gemini-3.8-flash-high")]
    [InlineData("   ", "gemini-3.8-flash-high")]
    [InlineData("gemini-3.8-flash-low", "gemini-3.8-flash-low")]
    [InlineData("gemini-3.8-flash-medium", "gemini-3.8-flash-medium")]
    [InlineData("Gemini-3.8-Flash-High", "gemini-3.8-flash-high")]
    [InlineData("Claude 3.7 Sonnet", "claude-3-7-sonnet")]
    [InlineData("claude.sonnet.4.5", "claude-sonnet-4-5")]
    [InlineData("Gemini 4.0 Pro", "gemini-4-0-pro")]
    [InlineData("  gemini-4.5   flash  ", "gemini-4-5-flash")]
    public void NormalizeModelName_NormalizesProviderModelNames(string? input, string expected)
    {
        var actual = AntigravityCliTransport.NormalizeModelName(input);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildArguments_IncludesHeadlessFlagsAndNormalizedModel()
    {
        var args = AntigravityCliTransport.BuildArguments("Claude 3.7 Sonnet");

        Assert.Equal(
            "--dangerously-skip-permissions --input-format text --model claude-3-7-sonnet --disable-slash-commands",
            args);
    }

    [Fact]
    public void BuildPrompt_FormatsSystemAndConversationMessages()
    {
        var messages = new[]
        {
            new ChatMessage(ChatRole.System, "Stay in character as a villager."),
            new ChatMessage(ChatRole.System, "Name: Alwin\nSettlement: Gostovia"),
            new ChatMessage(ChatRole.User, "How is the harvest?"),
            new ChatMessage(ChatRole.Assistant, "The rye looks strong this autumn."),
            new ChatMessage(ChatRole.User, "   "),
            new ChatMessage(ChatRole.User, "Do you need help?")
        };

        var prompt = AntigravityCliTransport.BuildPrompt(messages);

        Assert.StartsWith("[System]", prompt);
        Assert.Contains("Stay in character as a villager.", prompt);
        Assert.Contains("Name: Alwin\nSettlement: Gostovia", prompt);
        Assert.Contains("User: How is the harvest?", prompt);
        Assert.Contains("Assistant: The rye looks strong this autumn.", prompt);
        Assert.Contains("User: Do you need help?", prompt);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("   ", "")]
    [InlineData("  Good morning, traveler!  ", "Good morning, traveler!")]
    [InlineData("```\nGood morning, traveler!\n```", "Good morning, traveler!")]
    [InlineData("```markdown\nLine one.\nLine two.\n```", "Line one.\nLine two.")]
    [InlineData("```text\r\nStripped fence reply.\r\n```", "Stripped fence reply.")]
    public void ParseReply_TrimsAndStripsOuterMarkdownFences(string? raw, string expected)
    {
        var parsed = AntigravityCliTransport.ParseReply(raw);

        Assert.Equal(expected, parsed);
    }

    [Fact]
    public async Task CompleteChatAsync_InvokesRunnerAndStripsMarkdownFence()
    {
        string? capturedArgs = null;
        string? capturedPrompt = null;
        Action<string>? capturedChunkCallback = null;

        var config = CerebrumConfig.FromPreset(LlmProviderPreset.Antigravity, model: "gemini-3.8-flash-medium");
        using var transport = new AntigravityCliTransport(
            config,
            (cliPath, arguments, prompt, onChunk, ct) =>
            {
                capturedArgs = arguments;
                capturedPrompt = prompt;
                capturedChunkCallback = onChunk;
                return Task.FromResult("```text\nThe fields are ready for plowing.\n```");
            });

        var result = await transport.CompleteChatAsync(
        [
            new ChatMessage(ChatRole.System, "Speak concisely."),
            new ChatMessage(ChatRole.User, "How are the fields?")
        ]);

        Assert.Equal(
            "--dangerously-skip-permissions --input-format text --model gemini-3.8-flash-medium --disable-slash-commands",
            capturedArgs);
        Assert.NotNull(capturedPrompt);
        Assert.Contains("Speak concisely.", capturedPrompt);
        Assert.Contains("User: How are the fields?", capturedPrompt);
        Assert.Null(capturedChunkCallback);
        Assert.Equal("The fields are ready for plowing.", result.Content);
        Assert.Equal("stop", result.FinishReason);
    }

    [Fact]
    public async Task CompleteChatAsync_PropagatesNonZeroExitCodeError()
    {
        var config = CerebrumConfig.FromPreset(LlmProviderPreset.Antigravity);
        using var transport = new AntigravityCliTransport(
            config,
            (_, _, _, _, _) => throw new InvalidOperationException("Antigravity CLI exited with code 1: authentication required"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.CompleteChatAsync([new ChatMessage(ChatRole.User, "Hello")]));

        Assert.Contains("exited with code 1", ex.Message);
    }

    [Fact]
    public async Task StreamChatAsync_EmitsLineByLineDeltas()
    {
        var config = CerebrumConfig.FromPreset(LlmProviderPreset.Antigravity);
        using var transport = new AntigravityCliTransport(
            config,
            (_, _, _, onChunk, _) =>
            {
                onChunk?.Invoke("First line.");
                onChunk?.Invoke("\nSecond line.");
                return Task.FromResult("First line.\nSecond line.");
            });

        var deltas = new List<string>();
        var result = await transport.StreamChatAsync(
            [new ChatMessage(ChatRole.User, "Tell me news.")],
            delta => deltas.Add(delta));

        Assert.Equal(["First line.", "\nSecond line."], deltas);
        Assert.Equal("First line.\nSecond line.", result.Content);
        Assert.Equal("stop", result.FinishReason);
    }

    [Fact]
    public async Task StreamChatAsync_EmitsFinalCleanedTextWhenRunnerEmitsNoChunks()
    {
        var config = CerebrumConfig.FromPreset(LlmProviderPreset.Antigravity);
        using var transport = new AntigravityCliTransport(
            config,
            (_, _, _, _, _) => Task.FromResult("```\nFallback streamed reply.\n```"));

        var deltas = new List<string>();
        var result = await transport.StreamChatAsync(
            [new ChatMessage(ChatRole.User, "Hello")],
            delta => deltas.Add(delta));

        Assert.Equal(["Fallback streamed reply."], deltas);
        Assert.Equal("Fallback streamed reply.", result.Content);
    }

    [Fact]
    public async Task OpenAiCompatibleLlmClient_DelegatesToAntigravityTransportWithoutHttpCalls()
    {
        var httpCalled = false;
        using var failingHttpHandler = new DelegateHttpMessageHandler((_, _) =>
        {
            httpCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var config = CerebrumConfig.FromPreset(LlmProviderPreset.Antigravity);
        var runnerCalls = 0;
        using var transport = new AntigravityCliTransport(
            config,
            (_, _, _, onChunk, _) =>
            {
                runnerCalls++;
                onChunk?.Invoke("Streamed from agy");
                return Task.FromResult("Streamed from agy");
            });

        using var client = new OpenAiCompatibleLlmClient(config, failingHttpHandler, transport);
        var messages = new[] { new ChatMessage(ChatRole.User, "Greetings") };

        var completeResult = await client.CompleteChatAsync(messages);
        var deltas = new List<string>();
        var streamResult = await client.StreamChatAsync(messages, deltas.Add);

        Assert.False(httpCalled);
        Assert.Equal(2, runnerCalls);
        Assert.Equal("Streamed from agy", completeResult.Content);
        Assert.Equal("Streamed from agy", streamResult.Content);
        Assert.Equal(["Streamed from agy"], deltas);
    }

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}
