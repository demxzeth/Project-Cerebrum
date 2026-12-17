using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Llm;
using Xunit;

namespace Cerebrum.Tests;

public sealed class OpenAiCompatibleLlmClientTests
{
    [Fact]
    public async Task CompleteChatAsync_SendsExpectedRequestAndParsesUsageWithCachedTokens()
    {
        Uri? capturedUri = null;
        HttpMethod? capturedMethod = null;
        AuthenticationHeaderValue? capturedAuth = null;
        string? capturedBody = null;

        var responseJson = """
            {
              "id": "chatcmpl-123",
              "choices": [
                {
                  "index": 0,
                  "message": {
                    "role": "assistant",
                    "content": "Good day, traveler. The harvest looks promising."
                  },
                  "finish_reason": "stop"
                }
              ],
              "usage": {
                "prompt_tokens": 320,
                "completion_tokens": 18,
                "prompt_tokens_details": {
                  "cached_tokens": 256
                }
              }
            }
            """;

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            capturedUri = request.RequestUri;
            capturedMethod = request.Method;
            capturedAuth = request.Headers.Authorization;
            capturedBody = await request.Content!.ReadAsStringAsync(ct);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var config = new CerebrumConfig
        {
            ApiBaseUrl = "https://api.example.test/v1/",
            ApiKey = "sk-test-token",
            Model = "gpt-4o-mini",
            Temperature = 0.6f,
            MaxTokens = 180,
            TimeoutSeconds = 10
        };

        using var client = new OpenAiCompatibleLlmClient(config, handler);
        var messages = new[]
        {
            new ChatMessage(ChatRole.System, "Stay in character."),
            new ChatMessage(ChatRole.User, "How are the crops?"),
            new ChatMessage(ChatRole.Assistant, "They grow well."),
            new ChatMessage(ChatRole.User, "Glad to hear it.")
        };

        var result = await client.CompleteChatAsync(messages);

        Assert.Equal(HttpMethod.Post, capturedMethod);
        Assert.Equal("https://api.example.test/v1/chat/completions", capturedUri?.ToString());
        Assert.NotNull(capturedAuth);
        Assert.Equal("Bearer", capturedAuth!.Scheme);
        Assert.Equal("sk-test-token", capturedAuth.Parameter);

        Assert.NotNull(capturedBody);
        using var reqDoc = JsonDocument.Parse(capturedBody!);
        var reqRoot = reqDoc.RootElement;
        Assert.Equal("gpt-4o-mini", reqRoot.GetProperty("model").GetString());
        Assert.Equal(0.6f, reqRoot.GetProperty("temperature").GetSingle(), precision: 3);
        Assert.Equal(180, reqRoot.GetProperty("max_tokens").GetInt32());
        Assert.False(reqRoot.GetProperty("stream").GetBoolean());
        Assert.False(reqRoot.TryGetProperty("stream_options", out _));

        var wireMessages = reqRoot.GetProperty("messages");
        Assert.Equal(4, wireMessages.GetArrayLength());
        Assert.Equal("system", wireMessages[0].GetProperty("role").GetString());
        Assert.Equal("user", wireMessages[1].GetProperty("role").GetString());
        Assert.Equal("assistant", wireMessages[2].GetProperty("role").GetString());
        Assert.Equal("user", wireMessages[3].GetProperty("role").GetString());

        Assert.Equal("Good day, traveler. The harvest looks promising.", result.Content);
        Assert.Equal(320, result.PromptTokens);
        Assert.Equal(18, result.CompletionTokens);
        Assert.Equal(256, result.CachedPromptTokens);
        Assert.Equal("stop", result.FinishReason);
    }

    [Fact]
    public async Task CompleteChatAsync_OpenRouter_DoesNotSendReasoningOverride()
    {
        string? capturedBody = null;

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            capturedBody = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"choices":[{"message":{"role":"assistant","content":"Hello."},"finish_reason":"stop"}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var config = new CerebrumConfig
        {
            Provider = LlmProviderPreset.OpenRouter,
            ApiBaseUrl = "https://openrouter.ai/api/v1/",
            ApiKey = "sk-or-test",
            Model = "z-ai/glm-5.3:free",
            MaxTokens = 900,
            TimeoutSeconds = 10
        };

        using var client = new OpenAiCompatibleLlmClient(config, handler);
        var result = await client.CompleteChatAsync([new ChatMessage(ChatRole.User, "Hi")]);

        Assert.Equal("Hello.", result.Content);
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.False(doc.RootElement.TryGetProperty("reasoning", out _));
        Assert.Equal(900, doc.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Theory]
    [InlineData(LlmProviderPreset.Ollama)]
    [InlineData(LlmProviderPreset.OpenRouter)]
    [InlineData(LlmProviderPreset.Gemini)]
    [InlineData(LlmProviderPreset.Groq)]
    public async Task CompleteChatAsync_RetriesWithoutMaxTokensOnTokenLimit400_ForAllProviders(LlmProviderPreset provider)
    {
        var callCount = 0;
        var sawMaxTokensOnFirst = false;
        var sawMaxTokensOnSecond = true;

        string responseJson = """{"choices":[{"message":{"role":"assistant","content":"Recovered."},"finish_reason":"stop"}]}""";

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            callCount++;
            var body = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var hasMaxTokens = doc.RootElement.TryGetProperty("max_tokens", out _);

            if (callCount == 1)
            {
                sawMaxTokensOnFirst = hasMaxTokens;
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"max_tokens is too large: maximum context length exceeded\"}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            sawMaxTokensOnSecond = hasMaxTokens;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var config = new CerebrumConfig
        {
            Provider = provider,
            ApiBaseUrl = "https://api.example.test/v1/",
            Model = "test-model",
            MaxTokens = 5120,
            TimeoutSeconds = 10
        };

        using var client = new OpenAiCompatibleLlmClient(config, handler);
        var result = await client.CompleteChatAsync([new ChatMessage(ChatRole.User, "Hi")]);

        Assert.Equal(2, callCount);
        Assert.True(sawMaxTokensOnFirst);
        Assert.False(sawMaxTokensOnSecond);
        Assert.Equal("Recovered.", result.Content);
    }

    [Fact]
    public async Task StreamChatAsync_RetriesWithoutMaxTokensOnTokenLimit400_KeepingToolsAndStreamOptions()
    {
        var callCount = 0;
        var secondBody = string.Empty;

        const string ssePayload =
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"Streamed after token fallback.\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            callCount++;
            var body = await request.Content!.ReadAsStringAsync(ct);
            if (callCount == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        "{\"error\":{\"message\":\"The requested max_tokens exceeds the model token limit.\"}}",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            secondBody = body;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream")
            };
        });

        var config = new CerebrumConfig
        {
            Provider = LlmProviderPreset.OpenAi,
            ApiBaseUrl = "https://api.openai.com/v1/",
            Model = "gpt-4o-mini",
            MaxTokens = 5120,
            SendStreamOptions = true,
            TimeoutSeconds = 10
        };

        using var client = new OpenAiCompatibleLlmClient(config, handler);
        var deltas = new List<string>();
        var result = await client.StreamChatAsync(
            [new ChatMessage(ChatRole.User, "Hello")],
            deltas.Add,
            includeTools: true);

        Assert.Equal(2, callCount);
        using var doc = JsonDocument.Parse(secondBody);
        Assert.False(doc.RootElement.TryGetProperty("max_tokens", out _));
        Assert.True(doc.RootElement.TryGetProperty("tools", out _));
        Assert.True(doc.RootElement.TryGetProperty("stream_options", out _));
        Assert.Equal("Streamed after token fallback.", result.Content);
        Assert.Equal(["Streamed after token fallback."], deltas);
    }

    [Fact]
    public async Task CompleteChatAsync_ParsesPromptCacheHitTokensAndOmitsAuthHeaderWhenApiKeyEmpty()
    {
        AuthenticationHeaderValue? capturedAuth = null;

        var responseJson = """
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "Greetings." },
                  "finish_reason": "stop"
                }
              ],
              "usage": {
                "prompt_tokens": 100,
                "completion_tokens": 5,
                "prompt_cache_hit_tokens": 80
              }
            }
            """;

        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedAuth = request.Headers.Authorization;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            });
        });

        var config = new CerebrumConfig
        {
            ApiBaseUrl = "http://localhost:11434",
            ApiKey = string.Empty
        };

        using var client = new OpenAiCompatibleLlmClient(config, handler);
        var result = await client.CompleteChatAsync([new ChatMessage(ChatRole.User, "Hello")]);

        Assert.Null(capturedAuth);
        Assert.Equal("Greetings.", result.Content);
        Assert.Equal(100, result.PromptTokens);
        Assert.Equal(5, result.CompletionTokens);
        Assert.Equal(80, result.CachedPromptTokens);
    }

    [Fact]
    public async Task CompleteChatAsync_ThrowsHttpRequestExceptionOnErrorStatus()
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                ReasonPhrase = "Too Many Requests",
                Content = new StringContent("{\"error\":\"rate_limited\"}", Encoding.UTF8, "application/json")
            }));

        using var client = new OpenAiCompatibleLlmClient(new CerebrumConfig(), handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.CompleteChatAsync([new ChatMessage(ChatRole.User, "Hi")]));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Contains("429", ex.Message);
        Assert.Contains("rate_limited", ex.Message);
    }

    [Fact]
    public async Task StreamChatAsync_AssemblesFragmentedSseChunksAndInvokesOnDelta()
    {
        string? capturedBody = null;
        string? acceptHeader = null;

        var ssePayload =
            ": keep-alive heartbeat\n\n" +
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"Hello\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\", \"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"traveler!\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":140,\"completion_tokens\":6,\"prompt_tokens_details\":{\"cached_tokens\":120}}}\n\n" +
            "data: [DONE]\n\n";

        var payloadBytes = Encoding.UTF8.GetBytes(ssePayload);

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            capturedBody = await request.Content!.ReadAsStringAsync(ct);
            acceptHeader = request.Headers.Accept.ToString();

            // Deliver bytes in tiny 7-byte slices to verify resilience across arbitrary chunk boundaries.
            var chunkedStream = new FragmentedReadStream(payloadBytes, maxChunkSize: 7);
            var content = new StreamContent(chunkedStream);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        using var client = new OpenAiCompatibleLlmClient(new CerebrumConfig(), handler);
        var deltas = new List<string>();

        var result = await client.StreamChatAsync(
            [new ChatMessage(ChatRole.User, "Hello")],
            delta => deltas.Add(delta));

        Assert.Contains("text/event-stream", acceptHeader);
        Assert.NotNull(capturedBody);
        using var reqDoc = JsonDocument.Parse(capturedBody!);
        Assert.True(reqDoc.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(reqDoc.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());

        Assert.Equal(["Hello", ", ", "traveler!"], deltas);
        Assert.Equal("Hello, traveler!", result.Content);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal(140, result.PromptTokens);
        Assert.Equal(6, result.CompletionTokens);
        Assert.Equal(120, result.CachedPromptTokens);
    }

    [Fact]
    public async Task StreamChatAsync_FallsBackToJsonWhenServerReturnsApplicationJson()
    {
        var jsonResponse = """
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "Non-streamed fallback answer." },
                  "finish_reason": "stop"
                }
              ],
              "usage": {
                "prompt_tokens": 55,
                "completion_tokens": 9
              }
            }
            """;

        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonResponse, Encoding.UTF8, "application/json")
            }));

        using var client = new OpenAiCompatibleLlmClient(new CerebrumConfig(), handler);
        var deltas = new List<string>();

        var result = await client.StreamChatAsync(
            [new ChatMessage(ChatRole.User, "Test fallback")],
            delta => deltas.Add(delta));

        Assert.Single(deltas);
        Assert.Equal("Non-streamed fallback answer.", deltas[0]);
        Assert.Equal("Non-streamed fallback answer.", result.Content);
        Assert.Equal(55, result.PromptTokens);
        Assert.Equal(9, result.CompletionTokens);
        Assert.Equal("stop", result.FinishReason);
    }

    [Fact]
    public async Task CompleteChatAsync_RespectsCancellationToken()
    {
        using var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var client = new OpenAiCompatibleLlmClient(new CerebrumConfig { TimeoutSeconds = 30 }, handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.CompleteChatAsync([new ChatMessage(ChatRole.User, "Cancel me")], cts.Token));
    }

    [Fact]
    public async Task StreamChatAsync_RespectsMidStreamCancellation()
    {
        using var cts = new CancellationTokenSource();
        var blockingStream = new CancellingSseStream(
            firstChunk: "data: {\"choices\":[{\"delta\":{\"content\":\"Part1\"}}]}\n\n",
            onFirstChunkRead: () => cts.Cancel());

        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            var content = new StreamContent(blockingStream);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

        using var client = new OpenAiCompatibleLlmClient(new CerebrumConfig { TimeoutSeconds = 30 }, handler);
        var deltas = new List<string>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.StreamChatAsync(
                [new ChatMessage(ChatRole.User, "Stream")],
                delta => deltas.Add(delta),
                cts.Token));

        Assert.Equal(["Part1"], deltas);
    }

    [Fact]
    public async Task CompleteChatAsync_WithIncludeTools_ParsesNativeToolCalls()
    {
        string? capturedBody = null;
        var responseJson = """
            {
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": "Pleased to meet you!",
                    "tool_calls": [
                      {
                        "id": "call_1",
                        "type": "function",
                        "function": {
                          "name": "remember_player_name",
                          "arguments": "{\"name\": \"Расимир\"}"
                        }
                      }
                    ]
                  },
                  "finish_reason": "tool_calls"
                }
              ]
            }
            """;

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            capturedBody = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        using var client = new OpenAiCompatibleLlmClient(new CerebrumConfig(), handler);
        var result = await client.CompleteChatAsync(
            [new ChatMessage(ChatRole.User, "My name is Racimir")],
            includeTools: true);

        using var reqDoc = JsonDocument.Parse(capturedBody!);
        Assert.True(reqDoc.RootElement.TryGetProperty("tools", out var toolsProp));
        Assert.Equal(25, toolsProp.GetArrayLength());

        Assert.Equal("Pleased to meet you!", result.Content);
        Assert.NotNull(result.NativeToolCalls);
        Assert.Single(result.NativeToolCalls!);
        Assert.Equal("remember_player_name", result.NativeToolCalls![0].Name);
        Assert.Equal("Расимир", result.NativeToolCalls[0].Arguments["name"]);
    }

    [Fact]
    public async Task StreamChatAsync_WithIncludeTools_AssemblesDeltaToolCallsAndRetries400WithoutStreamOptions()
    {
        var callCount = 0;
        var sawStreamOptionsOnFirst = false;
        var sawStreamOptionsOnSecond = false;

        var ssePayload =
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"Here we go.\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"adjust_affection\",\"arguments\":\"{\\\"delta\\\": \"}}]}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"4}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
            "data: [DONE]\n\n";

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            callCount++;
            var body = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var hasStreamOptions = doc.RootElement.TryGetProperty("stream_options", out _);

            if (callCount == 1)
            {
                sawStreamOptionsOnFirst = hasStreamOptions;
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"stream_options unsupported\"}", Encoding.UTF8, "application/json")
                };
            }

            sawStreamOptionsOnSecond = hasStreamOptions;
            var content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        using var client = new OpenAiCompatibleLlmClient(new CerebrumConfig { SendStreamOptions = true }, handler);
        var deltas = new List<string>();
        var result = await client.StreamChatAsync(
            [new ChatMessage(ChatRole.User, "Thanks!")],
            deltas.Add,
            includeTools: true);

        Assert.Equal(2, callCount);
        Assert.True(sawStreamOptionsOnFirst);
        Assert.False(sawStreamOptionsOnSecond);
        Assert.Equal(["Here we go."], deltas);
        Assert.NotNull(result.NativeToolCalls);
        Assert.Single(result.NativeToolCalls!);
        Assert.Equal("adjust_affection", result.NativeToolCalls![0].Name);
        Assert.Equal("4", result.NativeToolCalls[0].Arguments["delta"]);
    }

    [Fact]
    public async Task CompleteChatAsync_WithIncludeTools_RetriesWithoutToolsOnHttp400()
    {
        var callCount = 0;
        var sawToolsOnFirst = false;
        var sawToolsOnSecond = true;

        var responseJson = """
            {
              "choices": [
                {
                  "message": { "role": "assistant", "content": "Tools disabled fallback reply." },
                  "finish_reason": "stop"
                }
              ]
            }
            """;

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            callCount++;
            var body = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var hasTools = doc.RootElement.TryGetProperty("tools", out _);

            if (callCount == 1)
            {
                sawToolsOnFirst = hasTools;
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"tools not supported\"}", Encoding.UTF8, "application/json")
                };
            }

            sawToolsOnSecond = hasTools;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        using var client = new OpenAiCompatibleLlmClient(new CerebrumConfig(), handler);
        var result = await client.CompleteChatAsync(
            [new ChatMessage(ChatRole.User, "Hello")],
            includeTools: true);

        Assert.Equal(2, callCount);
        Assert.True(sawToolsOnFirst);
        Assert.False(sawToolsOnSecond);
        Assert.Equal("Tools disabled fallback reply.", result.Content);
    }

    [Fact]
    public async Task StreamChatAsync_WithIncludeTools_RetriesWithoutToolsOnHttp400()
    {
        var callCount = 0;
        var sawToolsOnFirst = false;
        var sawToolsOnSecond = true;

        var ssePayload =
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"Streamed without tools.\"},\"finish_reason\":\"stop\"}]}\n\n" +
            "data: [DONE]\n\n";

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            callCount++;
            var body = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var hasTools = doc.RootElement.TryGetProperty("tools", out _);

            if (callCount == 1)
            {
                sawToolsOnFirst = hasTools;
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"tools unsupported\"}", Encoding.UTF8, "application/json")
                };
            }

            sawToolsOnSecond = hasTools;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream")
            };
        });

        using var client = new OpenAiCompatibleLlmClient(new CerebrumConfig { SendStreamOptions = false }, handler);
        var deltas = new List<string>();
        var result = await client.StreamChatAsync(
            [new ChatMessage(ChatRole.User, "Hello")],
            deltas.Add,
            includeTools: true);

        Assert.Equal(2, callCount);
        Assert.True(sawToolsOnFirst);
        Assert.False(sawToolsOnSecond);
        Assert.Equal(["Streamed without tools."], deltas);
        Assert.Equal("Streamed without tools.", result.Content);
    }

    [Fact]
    public async Task CompleteChatAsync_UsesLatestConfigSnapshotPerRequest()
    {
        var capturedUrls = new List<string>();
        var capturedAuths = new List<string?>();

        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedUrls.Add(request.RequestUri!.ToString());
            capturedAuths.Add(request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8,
                    "application/json")
            });
        });

        var currentSnapshot = CerebrumConfig.FromPreset(LlmProviderPreset.OpenAi, apiKey: "openai-secret");
        using var client = new OpenAiCompatibleLlmClient(
            currentSnapshot,
            handler,
            configSnapshotProvider: () => currentSnapshot);

        await client.CompleteChatAsync([new ChatMessage(ChatRole.User, "Hi")]);

        currentSnapshot = CerebrumConfig.FromPreset(LlmProviderPreset.DeepSeek, apiKey: "deepseek-secret");
        await client.CompleteChatAsync([new ChatMessage(ChatRole.User, "Hi again")]);

        Assert.Equal(2, capturedUrls.Count);
        Assert.Contains("openai.com", capturedUrls[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("openai-secret", capturedAuths[0]);
        Assert.Contains("deepseek.com", capturedUrls[1], StringComparison.OrdinalIgnoreCase);
        Assert.Equal("deepseek-secret", capturedAuths[1]);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _responder(request, cancellationToken);
    }

    private sealed class FragmentedReadStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxChunkSize;
        private int _position;

        public FragmentedReadStream(byte[] data, int maxChunkSize)
        {
            _data = data;
            _maxChunkSize = Math.Max(1, maxChunkSize);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _data.Length)
            {
                return 0;
            }

            var toCopy = Math.Min(Math.Min(count, _maxChunkSize), _data.Length - _position);
            Buffer.BlockCopy(_data, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position >= _data.Length)
            {
                return ValueTask.FromResult(0);
            }

            var toCopy = Math.Min(Math.Min(buffer.Length, _maxChunkSize), _data.Length - _position);
            _data.AsSpan(_position, toCopy).CopyTo(buffer.Span);
            _position += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancellingSseStream : Stream
    {
        private readonly byte[] _firstChunk;
        private readonly Action _onFirstChunkRead;
        private bool _firstReadDone;

        public CancellingSseStream(string firstChunk, Action onFirstChunkRead)
        {
            _firstChunk = Encoding.UTF8.GetBytes(firstChunk);
            _onFirstChunkRead = onFirstChunkRead;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _firstChunk.Length;
        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_firstReadDone)
            {
                _firstReadDone = true;
                var len = Math.Min(buffer.Length, _firstChunk.Length);
                _firstChunk.AsSpan(0, len).CopyTo(buffer.Span);
                return len;
            }

            _onFirstChunkRead();
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return 0;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
