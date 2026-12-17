using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Tools;

namespace Cerebrum.Core.Llm;

public sealed class OpenAiCompatibleLlmClient : ILlmClient
{
    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly WireToolDefinition[] CerebrumToolDefinitions =
    [
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.AdjustAffectionTool,
                Description: "Adjust the NPC's affection toward the player based on the conversation.",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        delta = new { type = "integer", description = "Change in affection from -10 to 10." },
                        reason = new { type = "string", description = "Short reason for the affection change." }
                    },
                    required = new[] { "delta" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.AdjustMoodTool,
                Description: "Adjust the NPC's current mood based on the conversation.",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        delta = new { type = "integer", description = "Change in mood from -15 to 15." },
                        reason = new { type = "string", description = "Short reason for the mood change." }
                    },
                    required = new[] { "delta" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.RememberPlayerNameTool,
                Description: "Remember the player's name after they introduce themselves.",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        name = new { type = "string", description = "The player's stated name." }
                    },
                    required = new[] { "name" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.TriggerVanillaReplyTool,
                Description: "Trigger a vanilla gameplay dialogue option such as trade, quest, recruitment, or romance.",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        reply_hint = new { type = "string", description = "Hint for the vanilla option, e.g. trade, quest, recruit, romance." }
                    },
                    required = new[] { "reply_hint" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.GiveCoinsTool,
                Description: "Gift a modest amount of coins (1-120) from the NPC to the player.",
                Parameters: new
                {
                    type = "object",
                    properties = new { amount = new { type = "integer", description = "Coins to give (1-120)." } },
                    required = new[] { "amount" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.RequestCoinsTool,
                Description: "Accept coins (1-1000) paid by the player as a bribe, tip, fee, or gift.",
                Parameters: new
                {
                    type = "object",
                    properties = new { amount = new { type = "integer", description = "Coins to take from player (1-1000)." } },
                    required = new[] { "amount" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.GiveItemTool,
                Description: "Give a small item (1-10) such as herbs, food, or basic supplies to the player.",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        item = new { type = "string", description = "Item row name or localized name." },
                        count = new { type = "integer", description = "Quantity (1-10)." }
                    },
                    required = new[] { "item" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.TakeItemTool,
                Description: "Receive an item (1-30) from the player's inventory.",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        item = new { type = "string", description = "Item row name or localized name." },
                        count = new { type = "integer", description = "Quantity (1-30)." }
                    },
                    required = new[] { "item" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.CarryItemsTool,
                Description: "Offer to carry heavy items (up to 45 kg total) for the player while accompanying them.",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        item = new { type = "string", description = "Item to take into companion pack." },
                        count = new { type = "integer", description = "Quantity (1-50)." }
                    },
                    required = new[] { "item" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.ReturnCarriedItemsTool,
                Description: "Return all carried items back to the player's inventory.",
                Parameters: new { type = "object", properties = new { } })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.UnloadCarriedItemsTool,
                Description: "Deposit all carried items into the player's village storage (or return to player).",
                Parameters: new { type = "object", properties = new { } })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.BargainPriceTool,
                Description: "Apply a temporary merchant discount (negative percent, e.g. -15) or markup (positive percent, e.g. 20).",
                Parameters: new
                {
                    type = "object",
                    properties = new { percent = new { type = "integer", description = "Buy price delta percent (-25 to 35)." } },
                    required = new[] { "percent" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.FollowPlayerTool,
                Description: "Follow the player as a companion (mode: follow, hunt, or guard).",
                Parameters: new
                {
                    type = "object",
                    properties = new { mode = new { type = "string", description = "follow, hunt, or guard." } }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.StopFollowingTool,
                Description: "Stop accompanying the player and return to daily routine.",
                Parameters: new { type = "object", properties = new { } })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.LeadPlayerTool,
                Description: "Physically walk and guide the player to a named landmark, building, or NPC.",
                Parameters: new
                {
                    type = "object",
                    properties = new { target = new { type = "string", description = "Building, landmark, or villager name." } },
                    required = new[] { "target" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.PlayEmoteTool,
                Description: "Perform a physical gesture/emote during speech (wave, nod, shake_head, cheer, laugh, shrug, point, bow, clap).",
                Parameters: new
                {
                    type = "object",
                    properties = new { emote = new { type = "string", description = "Emote name." } },
                    required = new[] { "emote" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.CreateFavorQuestTool,
                Description: "Ask the player for a dynamic favor to bring an item within 1-3 days for coins and reputation.",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        item = new { type = "string", description = "Requested item." },
                        count = new { type = "integer", description = "Quantity (1-30)." },
                        reward_coins = new { type = "integer", description = "Coin reward (10-300)." },
                        days = new { type = "integer", description = "Days until deadline (1-3)." }
                    },
                    required = new[] { "item" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.CompleteFavorQuestTool,
                Description: "Complete the active favor by collecting the promised items from the player and paying rewards.",
                Parameters: new { type = "object", properties = new { } })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.AssignWorkplaceTool,
                Description: "Reassign a village resident to a different workplace building.",
                Parameters: new
                {
                    type = "object",
                    properties = new { building = new { type = "string", description = "Building name or type." } },
                    required = new[] { "building" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.SetProductionFocusTool,
                Description: "Change a village building's production focus item.",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        building = new { type = "string", description = "Building name or type." },
                        item = new { type = "string", description = "Item or recipe focus." },
                        intensity = new { type = "integer", description = "Intensity percent (0-100)." }
                    },
                    required = new[] { "building", "item" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.TakeLoanTool,
                Description: "Issue a coin loan (20-500) to the player with 15-25% interest.",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        amount = new { type = "integer", description = "Principal coins (20-500)." },
                        interest_percent = new { type = "integer", description = "Interest rate (15-25)." }
                    },
                    required = new[] { "amount" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.RepayLoanTool,
                Description: "Collect repayment in full for the player's active loan.",
                Parameters: new { type = "object", properties = new { } })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.ResolveIncidentTool,
                Description: "Resolve an active seasonal village investigation with a verdict (forgive, fine, reprimand).",
                Parameters: new
                {
                    type = "object",
                    properties = new { verdict = new { type = "string", description = "forgive, fine, or reprimand." } },
                    required = new[] { "verdict" }
                })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.ConditionalRecruitTool,
                Description: "Recruit a willing traveler into the player's village once their conditions are met.",
                Parameters: new { type = "object", properties = new { } })),
        new WireToolDefinition(
            Type: "function",
            Function: new WireToolFunction(
                Name: ToolCallParser.MentorHeirTool,
                Description: "Record a daily upbringing lesson for the player's heir (extraction, hunting, farming, diplomacy, survival, production).",
                Parameters: new
                {
                    type = "object",
                    properties = new
                    {
                        skill = new { type = "string", description = "Skill focus." },
                        trait = new { type = "string", description = "Character trait taught." }
                    },
                    required = new[] { "skill", "trait" }
                }))
    ];

    private readonly CerebrumConfig _config;
    private readonly Func<CerebrumConfig> _configSnapshotProvider;
    private readonly HttpClient _httpClient;
    private readonly AntigravityCliTransport _antigravityTransport;
    private readonly bool _ownsAntigravityTransport;
    private bool _disposed;

    public OpenAiCompatibleLlmClient(
        CerebrumConfig config,
        HttpMessageHandler? httpMessageHandler = null,
        AntigravityCliTransport? antigravityTransport = null,
        Func<CerebrumConfig>? configSnapshotProvider = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _configSnapshotProvider = configSnapshotProvider ?? (() => _config);
        _httpClient = httpMessageHandler is null
            ? new HttpClient()
            : new HttpClient(httpMessageHandler, disposeHandler: false);
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        _ownsAntigravityTransport = antigravityTransport is null;
        _antigravityTransport = antigravityTransport ?? new AntigravityCliTransport(_config, configSnapshotProvider: _configSnapshotProvider);
    }

    public Task<LlmCompletionResult> CompleteChatAsync(
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default) =>
        CompleteChatAsync(messages, includeTools: false, cancellationToken);

    public async Task<LlmCompletionResult> CompleteChatAsync(
        IReadOnlyList<ChatMessage> messages,
        bool includeTools,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(messages);

        var cfg = _configSnapshotProvider();
        if (cfg.IsAntigravityProvider())
        {
            return await _antigravityTransport
                .CompleteChatAsync(messages, cancellationToken)
                .ConfigureAwait(false);
        }

        using var timeoutCts = CreateTimeoutCts(cancellationToken, Math.Max(1, cfg.TimeoutSeconds));
        var useTools = includeTools && cfg.EnableToolCalling;
        var includeMaxTokens = true;

        while (true)
        {
            try
            {
                return await CompleteChatCoreAsync(cfg, messages, useTools, includeMaxTokens, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            {
                // Some providers/models reject max_tokens larger than their context/completion window.
                if (includeMaxTokens && IsTokenLimitError(ex.Message))
                {
                    includeMaxTokens = false;
                    continue;
                }

                // Local models or servers without function-calling support may reject `tools` with HTTP 400.
                if (useTools)
                {
                    useTools = false;
                    continue;
                }

                // Last resort for other HTTP 400 token-limit variants: retry without max_tokens.
                if (includeMaxTokens)
                {
                    includeMaxTokens = false;
                    continue;
                }

                throw;
            }
        }
    }

    private async Task<LlmCompletionResult> CompleteChatCoreAsync(
        CerebrumConfig cfg,
        IReadOnlyList<ChatMessage> messages,
        bool includeTools,
        bool includeMaxTokens,
        CancellationToken cancellationToken)
    {
        using var request = BuildRequest(cfg, messages, stream: false, includeStreamOptions: false, includeTools: includeTools, includeMaxTokens: includeMaxTokens);
        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(cfg, response, cancellationToken).ConfigureAwait(false);

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseCompletionResponse(body);
    }

    public Task<LlmCompletionResult> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        Action<string> onDelta,
        CancellationToken cancellationToken = default) =>
        StreamChatAsync(messages, onDelta, includeTools: false, cancellationToken);

    public async Task<LlmCompletionResult> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        Action<string> onDelta,
        bool includeTools,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(onDelta);

        var cfg = _configSnapshotProvider();
        if (cfg.IsAntigravityProvider())
        {
            return await _antigravityTransport
                .StreamChatAsync(messages, onDelta, cancellationToken)
                .ConfigureAwait(false);
        }

        var useStreamOptions = cfg.SendStreamOptions;
        var useTools = includeTools && cfg.EnableToolCalling;
        var includeMaxTokens = true;

        while (true)
        {
            try
            {
                return await StreamChatCoreAsync(cfg, messages, onDelta, useStreamOptions, useTools, includeMaxTokens, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            {
                // Some providers/models reject max_tokens larger than their context/completion window.
                if (includeMaxTokens && IsTokenLimitError(ex.Message))
                {
                    includeMaxTokens = false;
                    continue;
                }

                if (useStreamOptions)
                {
                    // Some OpenAI-compatible servers reject stream_options with HTTP 400; retry without it.
                    useStreamOptions = false;
                    continue;
                }

                if (useTools)
                {
                    // Local models without function-calling support may reject `tools` with HTTP 400; retry without tools.
                    useTools = false;
                    continue;
                }

                // Last resort for other HTTP 400 token-limit variants: retry without max_tokens.
                if (includeMaxTokens)
                {
                    includeMaxTokens = false;
                    continue;
                }

                throw;
            }
        }
    }

    private static bool IsTokenLimitError(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("max_tokens", StringComparison.OrdinalIgnoreCase)
            || message.Contains("max tokens", StringComparison.OrdinalIgnoreCase)
            || message.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase)
            || message.Contains("context length", StringComparison.OrdinalIgnoreCase)
            || message.Contains("context window", StringComparison.OrdinalIgnoreCase)
            || message.Contains("maximum context", StringComparison.OrdinalIgnoreCase)
            || message.Contains("token limit", StringComparison.OrdinalIgnoreCase)
            || message.Contains("too many tokens", StringComparison.OrdinalIgnoreCase)
            || message.Contains("maximum number of tokens", StringComparison.OrdinalIgnoreCase)
            || message.Contains("output token", StringComparison.OrdinalIgnoreCase)
            || message.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase)
            || message.Contains("input is too long", StringComparison.OrdinalIgnoreCase)
            || message.Contains("reduce the length", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<LlmCompletionResult> StreamChatCoreAsync(
        CerebrumConfig cfg,
        IReadOnlyList<ChatMessage> messages,
        Action<string> onDelta,
        bool includeStreamOptions,
        bool includeTools,
        bool includeMaxTokens,
        CancellationToken cancellationToken)
    {
        var connectSeconds = Math.Max(3, cfg.StreamConnectTimeoutSeconds);
        var totalSeconds = Math.Max(connectSeconds, cfg.StreamTotalTimeoutSeconds);

        using var totalTimeoutCts = CreateTimeoutCts(cancellationToken, totalSeconds);
        using var connectTimeoutCts = CreateTimeoutCts(totalTimeoutCts.Token, connectSeconds);

        using var request = BuildRequest(cfg, messages, stream: true, includeStreamOptions: includeStreamOptions, includeTools: includeTools, includeMaxTokens: includeMaxTokens);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connectTimeoutCts.Token)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(cfg, response, connectTimeoutCts.Token).ConfigureAwait(false);

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            var jsonBody = await response.Content.ReadAsStringAsync(totalTimeoutCts.Token).ConfigureAwait(false);
            var singleResult = ParseCompletionResponse(jsonBody);
            if (!string.IsNullOrEmpty(singleResult.Content))
            {
                onDelta(singleResult.Content);
            }

            return singleResult;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(connectTimeoutCts.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

        var contentBuilder = new StringBuilder();
        var dataLinesBuffer = new StringBuilder();
        var toolCallBuilders = new SortedDictionary<int, StreamToolCallBuilder>();
        int? promptTokens = null;
        int? completionTokens = null;
        int? cachedPromptTokens = null;
        string? finishReason = null;
        var receivedFirstLine = false;

        while (true)
        {
            var readToken = receivedFirstLine ? totalTimeoutCts.Token : connectTimeoutCts.Token;
            readToken.ThrowIfCancellationRequested();

            var line = await reader.ReadLineAsync(readToken).ConfigureAwait(false);
            receivedFirstLine = true;

            if (line is null)
            {
                if (dataLinesBuffer.Length > 0)
                {
                    ProcessSsePayload(
                        dataLinesBuffer.ToString().Trim(),
                        contentBuilder,
                        onDelta,
                        toolCallBuilders,
                        ref promptTokens,
                        ref completionTokens,
                        ref cachedPromptTokens,
                        ref finishReason);
                    dataLinesBuffer.Clear();
                }

                break;
            }

            if (line.Length == 0)
            {
                if (dataLinesBuffer.Length > 0)
                {
                    var isDone = ProcessSsePayload(
                        dataLinesBuffer.ToString().Trim(),
                        contentBuilder,
                        onDelta,
                        toolCallBuilders,
                        ref promptTokens,
                        ref completionTokens,
                        ref cachedPromptTokens,
                        ref finishReason);
                    dataLinesBuffer.Clear();

                    if (isDone)
                    {
                        break;
                    }
                }

                continue;
            }

            // SSE comment / heartbeat line
            if (line[0] == ':')
            {
                continue;
            }

            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var payloadPart = line.Length > 5 && line[5] == ' '
                    ? line[6..]
                    : line[5..];

                if (string.Equals(payloadPart.Trim(), "[DONE]", StringComparison.Ordinal))
                {
                    if (dataLinesBuffer.Length > 0)
                    {
                        ProcessSsePayload(
                            dataLinesBuffer.ToString().Trim(),
                            contentBuilder,
                            onDelta,
                            toolCallBuilders,
                            ref promptTokens,
                            ref completionTokens,
                            ref cachedPromptTokens,
                            ref finishReason);
                        dataLinesBuffer.Clear();
                    }

                    break;
                }

                if (dataLinesBuffer.Length > 0)
                {
                    dataLinesBuffer.Append('\n');
                }

                dataLinesBuffer.Append(payloadPart);

                // If the accumulated buffer is already a complete JSON object, process immediately
                // so streaming deltas are delivered even if a server omits blank lines between data frames.
                var candidate = dataLinesBuffer.ToString().Trim();
                if (IsCompleteJsonObject(candidate))
                {
                    var isDone = ProcessSsePayload(
                        candidate,
                        contentBuilder,
                        onDelta,
                        toolCallBuilders,
                        ref promptTokens,
                        ref completionTokens,
                        ref cachedPromptTokens,
                        ref finishReason);
                    dataLinesBuffer.Clear();

                    if (isDone)
                    {
                        break;
                    }
                }
            }
        }

        var nativeToolCalls = BuildNativeToolCalls(toolCallBuilders);
        return new LlmCompletionResult(
            Content: contentBuilder.ToString(),
            PromptTokens: promptTokens,
            CompletionTokens: completionTokens,
            CachedPromptTokens: cachedPromptTokens,
            FinishReason: finishReason,
            NativeToolCalls: nativeToolCalls);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
        if (_ownsAntigravityTransport)
        {
            _antigravityTransport.Dispose();
        }
    }

    private static CancellationTokenSource CreateTimeoutCts(CancellationToken externalToken, int timeoutSeconds)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        return cts;
    }

    private static HttpRequestMessage BuildRequest(
        CerebrumConfig cfg,
        IReadOnlyList<ChatMessage> messages,
        bool stream,
        bool includeStreamOptions,
        bool includeTools,
        bool includeMaxTokens = true)
    {
        var url = cfg.ResolveChatCompletionsUrl();
        var request = new HttpRequestMessage(HttpMethod.Post, url);

        if (!string.IsNullOrWhiteSpace(cfg.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.ApiKey.Trim());
        }

        var payload = new ChatCompletionRequest
        {
            Model = string.IsNullOrWhiteSpace(cfg.Model) ? CerebrumConfig.DefaultModel : cfg.Model.Trim(),
            Messages = messages.Select(m => new WireChatMessage(MapRole(m.Role), m.Content)).ToArray(),
            Temperature = Math.Clamp(cfg.Temperature, 0f, 2f),
            MaxTokens = includeMaxTokens ? ResolveRequestMaxTokens(cfg) : null,
            Stream = stream,
            StreamOptions = stream && includeStreamOptions ? new StreamOptionsPayload(IncludeUsage: true) : null,
            Tools = includeTools && cfg.EnableToolCalling ? CerebrumToolDefinitions : null
            // Do not send an explicit "reasoning" override: some OpenRouter endpoints
            // (e.g. z-ai/glm-5.3:free) require reasoning and reject enabled=false with HTTP 400.
        };

        var json = JsonSerializer.Serialize(payload, RequestJsonOptions);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return request;
    }

    /// <summary>
    /// Applies conservative per-provider completion-token caps instead of forcing a
    /// single inflated value (previously OpenRouter always requested at least 8192).
    /// If a model still rejects the value, callers retry without `max_tokens`.
    /// </summary>
    private static int ResolveRequestMaxTokens(CerebrumConfig cfg)
    {
        var configured = Math.Max(16, cfg.MaxTokens);
        var providerCap = cfg.Provider switch
        {
            LlmProviderPreset.OpenAi => 16384,
            LlmProviderPreset.DeepSeek => 8192,
            LlmProviderPreset.Gemini => 8192,
            LlmProviderPreset.Groq => 8192,
            _ => configured
        };

        return Math.Min(configured, providerCap);
    }

    private static async Task EnsureSuccessAsync(CerebrumConfig cfg, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string errorBody;
        try
        {
            errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            errorBody = string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(cfg.ApiKey) && errorBody.Contains(cfg.ApiKey.Trim(), StringComparison.Ordinal))
        {
            errorBody = errorBody.Replace(cfg.ApiKey.Trim(), "***", StringComparison.Ordinal);
        }

        if (errorBody.Length > 512)
        {
            errorBody = errorBody[..512] + "...";
        }

        throw new HttpRequestException(
            $"LLM endpoint returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {errorBody}".Trim(),
            inner: null,
            statusCode: response.StatusCode);
    }

    private static LlmCompletionResult ParseCompletionResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new LlmCompletionResult(string.Empty);
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var content = string.Empty;
        string? finishReason = null;
        IReadOnlyList<LlmToolCallPayload>? nativeToolCalls = null;

        if (root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var firstChoice = choices[0];

            if (firstChoice.TryGetProperty("finish_reason", out var finishElement) &&
                finishElement.ValueKind == JsonValueKind.String)
            {
                finishReason = finishElement.GetString();
            }

            if (firstChoice.TryGetProperty("message", out var messageElement) &&
                messageElement.ValueKind == JsonValueKind.Object)
            {
                if (messageElement.TryGetProperty("content", out var contentElement))
                {
                    content = ExtractContentText(contentElement);
                }

                if (messageElement.TryGetProperty("tool_calls", out var toolCallsElement) &&
                    toolCallsElement.ValueKind == JsonValueKind.Array)
                {
                    var parsedCalls = new List<LlmToolCallPayload>();
                    foreach (var tc in toolCallsElement.EnumerateArray())
                    {
                        if (tc.ValueKind != JsonValueKind.Object ||
                            !tc.TryGetProperty("function", out var fnElement) ||
                            fnElement.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var name = fnElement.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                            ? nameEl.GetString() ?? string.Empty
                            : string.Empty;
                        var argsJson = fnElement.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String
                            ? argsEl.GetString() ?? string.Empty
                            : string.Empty;

                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            parsedCalls.Add(new LlmToolCallPayload(name.Trim(), ParseToolArgumentsJson(argsJson)));
                        }
                    }

                    if (parsedCalls.Count > 0)
                    {
                        nativeToolCalls = parsedCalls;
                    }
                }
            }
        }

        int? promptTokens = null;
        int? completionTokens = null;
        int? cachedPromptTokens = null;
        ExtractUsage(root, ref promptTokens, ref completionTokens, ref cachedPromptTokens);

        return new LlmCompletionResult(
            Content: content,
            PromptTokens: promptTokens,
            CompletionTokens: completionTokens,
            CachedPromptTokens: cachedPromptTokens,
            FinishReason: finishReason,
            NativeToolCalls: nativeToolCalls);
    }

    private static bool ProcessSsePayload(
        string payload,
        StringBuilder contentBuilder,
        Action<string> onDelta,
        SortedDictionary<int, StreamToolCallBuilder> toolCallBuilders,
        ref int? promptTokens,
        ref int? completionTokens,
        ref int? cachedPromptTokens,
        ref string? finishReason)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        if (string.Equals(payload, "[DONE]", StringComparison.Ordinal))
        {
            return true;
        }

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;

        if (root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var firstChoice = choices[0];

            if (firstChoice.TryGetProperty("delta", out var deltaElement) &&
                deltaElement.ValueKind == JsonValueKind.Object)
            {
                if (deltaElement.TryGetProperty("content", out var contentElement))
                {
                    var delta = ExtractContentText(contentElement);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        contentBuilder.Append(delta);
                        onDelta(delta);
                    }
                }

                if (deltaElement.TryGetProperty("tool_calls", out var deltaToolsElement) &&
                    deltaToolsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in deltaToolsElement.EnumerateArray())
                    {
                        if (tc.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var idx = tc.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out var idxVal)
                            ? idxVal
                            : 0;

                        if (!toolCallBuilders.TryGetValue(idx, out var builder))
                        {
                            builder = new StreamToolCallBuilder();
                            toolCallBuilders[idx] = builder;
                        }

                        if (tc.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                        {
                            if (fnEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                            {
                                builder.Name.Append(nameEl.GetString());
                            }

                            if (fnEl.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String)
                            {
                                builder.Arguments.Append(argsEl.GetString());
                            }
                        }
                    }
                }
            }

            if (firstChoice.TryGetProperty("finish_reason", out var finishElement) &&
                finishElement.ValueKind == JsonValueKind.String)
            {
                var reason = finishElement.GetString();
                if (!string.IsNullOrEmpty(reason))
                {
                    finishReason = reason;
                }
            }
        }

        ExtractUsage(root, ref promptTokens, ref completionTokens, ref cachedPromptTokens);
        return false;
    }

    private static IReadOnlyList<LlmToolCallPayload>? BuildNativeToolCalls(SortedDictionary<int, StreamToolCallBuilder> builders)
    {
        if (builders.Count == 0)
        {
            return null;
        }

        var list = new List<LlmToolCallPayload>(builders.Count);
        foreach (var builder in builders.Values)
        {
            var name = builder.Name.ToString().Trim();
            if (name.Length == 0)
            {
                continue;
            }

            var args = ParseToolArgumentsJson(builder.Arguments.ToString());
            list.Add(new LlmToolCallPayload(name, args));
        }

        return list.Count > 0 ? list : null;
    }

    private static IReadOnlyDictionary<string, string> ParseToolArgumentsJson(string? argumentsJson)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return dict;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return dict;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                dict[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                    JsonValueKind.Number => prop.Value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                    _ => prop.Value.GetRawText()
                };
            }
        }
        catch (JsonException)
        {
            // Ignore malformed tool arguments JSON.
        }

        return dict;
    }

    private static bool IsCompleteJsonObject(string text)
    {
        if (text.Length < 2 || text[0] != '{' || text[^1] != '}')
        {
            return false;
        }

        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ExtractContentText(JsonElement contentElement)
    {
        if (contentElement.ValueKind == JsonValueKind.String)
        {
            return contentElement.GetString() ?? string.Empty;
        }

        if (contentElement.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in contentElement.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                {
                    sb.Append(part.GetString());
                }
                else if (part.ValueKind == JsonValueKind.Object &&
                         part.TryGetProperty("text", out var textProp) &&
                         textProp.ValueKind == JsonValueKind.String)
                {
                    sb.Append(textProp.GetString());
                }
            }

            return sb.ToString();
        }

        return string.Empty;
    }

    private static void ExtractUsage(
        JsonElement root,
        ref int? promptTokens,
        ref int? completionTokens,
        ref int? cachedPromptTokens)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var ptVal))
        {
            promptTokens = ptVal;
        }

        if (usage.TryGetProperty("completion_tokens", out var ct) && ct.TryGetInt32(out var ctVal))
        {
            completionTokens = ctVal;
        }

        if (usage.TryGetProperty("prompt_tokens_details", out var details) &&
            details.ValueKind == JsonValueKind.Object &&
            details.TryGetProperty("cached_tokens", out var cached) &&
            cached.TryGetInt32(out var cachedVal))
        {
            cachedPromptTokens = cachedVal;
        }
        else if (usage.TryGetProperty("prompt_cache_hit_tokens", out var cacheHit) &&
                 cacheHit.TryGetInt32(out var cacheHitVal))
        {
            cachedPromptTokens = cacheHitVal;
        }
    }

    private static string MapRole(ChatRole role) => role switch
    {
        ChatRole.System => "system",
        ChatRole.User => "user",
        ChatRole.Assistant => "assistant",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unsupported chat role.")
    };

    private sealed class StreamToolCallBuilder
    {
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }

    private sealed class ChatCompletionRequest
    {
        public required string Model { get; init; }
        public required WireChatMessage[] Messages { get; init; }
        public float Temperature { get; init; }
        public int? MaxTokens { get; init; }
        public bool Stream { get; init; }
        public StreamOptionsPayload? StreamOptions { get; init; }
        public WireToolDefinition[]? Tools { get; init; }
    }

    private sealed record WireChatMessage(string Role, string Content);

    private sealed record StreamOptionsPayload(bool IncludeUsage);

    private sealed record WireToolDefinition(string Type, WireToolFunction Function);

    private sealed record WireToolFunction(string Name, string Description, object Parameters);
}
