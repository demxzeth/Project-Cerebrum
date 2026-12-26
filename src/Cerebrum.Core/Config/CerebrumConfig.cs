using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cerebrum.Core.Config;

public enum LlmProviderPreset
{
    Ollama,
    LmStudio,
    OpenAi,
    DeepSeek,
    OpenRouter,
    Groq,
    Gemini,
    Antigravity
}

public sealed record LlmProviderPresetInfo(
    LlmProviderPreset Preset,
    string DisplayName,
    string ApiBaseUrl,
    string DefaultModel,
    bool RequiresApiKey);

public sealed class CerebrumConfig
{
    public const string DefaultApiBaseUrl = "http://localhost:11434/v1";
    public const string DefaultModel = "qwen3:8b";
    public const string DefaultOpenRouterApiBaseUrl = "https://openrouter.ai/api/v1";
    public const string DefaultOpenRouterModel = "z-ai/glm-5.3:free";
    public const string AntigravityApiBaseUrl = "local://agy";
    public const string DefaultAntigravityModel = "gemini-4-hydrogen-low";
    public const int DefaultFreeTextToggleHotkeyVk = 0x09; // Tab
    public const string DefaultTtsEndpointUrl = "http://localhost:5002/v1/audio/speech";
    public const string DefaultTtsModel = "piper";
    public const string DefaultSttEndpointUrl = "http://localhost:8080/v1/audio/transcriptions";
    public const string DefaultSttModel = "whisper-1";
    public const int DefaultSttPushToTalkVk = 0x56; // V
    public const int DefaultGroupDialogueJoinKeyVk = 0x45; // 'E' (combined with Alt when GroupDialogueJoinRequiresAlt is true)
    public const int AlternateGroupDialogueJoinKeyVk = 0x6B; // VK_ADD (Numpad +)
    public const int LegacyGroupDialoguePlusKeyVk = 0xBB; // VK_OEM_PLUS (migrated to Alt+E in v3)
    public const int CurrentConfigVersion = 3;
    public const string VoiceEngineOff = "Off";
    public const string VoiceEngineGeminiLive = "GeminiLive";
    public const string VoiceEngineHttpTts = "HttpTts";
    public const string VoiceEngineWhisperStt = "WhisperStt";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly Dictionary<LlmProviderPreset, LlmProviderPresetInfo> PresetMap =
        new Dictionary<LlmProviderPreset, LlmProviderPresetInfo>
        {
            [LlmProviderPreset.Ollama] = new(
                LlmProviderPreset.Ollama,
                "Ollama (Local)",
                "http://localhost:11434/v1",
                "qwen3:8b",
                RequiresApiKey: false),
            [LlmProviderPreset.LmStudio] = new(
                LlmProviderPreset.LmStudio,
                "LM Studio (Local)",
                "http://localhost:1234/v1",
                "local-model",
                RequiresApiKey: false),
            [LlmProviderPreset.OpenAi] = new(
                LlmProviderPreset.OpenAi,
                "OpenAI",
                "https://api.openai.com/v1",
                "gpt-6.1-sol",
                RequiresApiKey: true),
            [LlmProviderPreset.DeepSeek] = new(
                LlmProviderPreset.DeepSeek,
                "DeepSeek",
                "https://api.deepseek.com/v1",
                "deepseek-flash",
                RequiresApiKey: true),
            [LlmProviderPreset.OpenRouter] = new(
                LlmProviderPreset.OpenRouter,
                "OpenRouter",
                DefaultOpenRouterApiBaseUrl,
                DefaultOpenRouterModel,
                RequiresApiKey: true),
            [LlmProviderPreset.Groq] = new(
                LlmProviderPreset.Groq,
                "Groq",
                "https://api.groq.com/openai/v1",
                "openai/gpt-oss-120b",
                RequiresApiKey: true),
            [LlmProviderPreset.Gemini] = new(
                LlmProviderPreset.Gemini,
                "Google Gemini (OpenAI-compatible)",
                "https://generativelanguage.googleapis.com/v1beta/openai",
                "gemini-4-hydrogen",
                RequiresApiKey: true),
            [LlmProviderPreset.Antigravity] = new(
                LlmProviderPreset.Antigravity,
                "Antigravity",
                AntigravityApiBaseUrl,
                DefaultAntigravityModel,
                RequiresApiKey: false)
        };

    public int ConfigVersion { get; set; } = CurrentConfigVersion;

    public bool EnableAiDialogue { get; set; } = true;

    public LlmProviderPreset Provider { get; set; } = LlmProviderPreset.OpenRouter;

    public string ApiBaseUrl { get; set; } = DefaultOpenRouterApiBaseUrl;

    public string ApiKey { get; set; } = string.Empty;

    public Dictionary<string, string> ProviderApiKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string AntigravityCliPath { get; set; } = string.Empty;

    public bool AntigravitySkipPermissions { get; set; } = true;

    public string Model { get; set; } = DefaultOpenRouterModel;

    public float Temperature { get; set; } = 0.7f;

    public int MaxTokens { get; set; } = 5120;

    public int TimeoutSeconds { get; set; } = 60;

    public bool EnableStreaming { get; set; } = true;

    public bool SendStreamOptions { get; set; } = true;

    public int StreamConnectTimeoutSeconds { get; set; } = 60;

    public int StreamTotalTimeoutSeconds { get; set; } = 90;

    public bool EnablePromptCaching { get; set; } = true;

    public bool EnableToolCalling { get; set; } = true;

    public bool EnableInventoryAndCoinActions { get; set; } = true;

    public bool EnableCompanionAndMovementActions { get; set; } = true;

    public bool EnableDynamicQuestsAndLoans { get; set; } = true;

    public bool EnableSocialAndProactiveEvents { get; set; } = true;

    public bool EnableAmbientChatter { get; set; } = true;

    public int MaxPromptContextChars { get; set; } = 32000;

    public string Language { get; set; } = "en";

    public int SlidingWindowTurns { get; set; } = 10;

    public int SummaryTriggerTurns { get; set; } = 14;

    public int FreeTextToggleHotkeyVk { get; set; } = DefaultFreeTextToggleHotkeyVk;

    public int MaxRetries { get; set; } = 2;

    public int RetryBaseDelayMs { get; set; } = 400;

    public bool EnableFallbackProvider { get; set; } = false;

    public LlmProviderPreset FallbackProvider { get; set; } = LlmProviderPreset.Ollama;

    public string FallbackApiBaseUrl { get; set; } = DefaultApiBaseUrl;

    public string FallbackModel { get; set; } = DefaultModel;

    /// <summary>
    /// Optional ordered list of fallback models on the same primary provider, tried automatically
    /// when the primary model hits HTTP 429, 5xx, or timeout (e.g. OpenRouter free-tier limits).
    /// </summary>
    public List<string> FallbackModels { get; set; } = new();

    public string FallbackApiKey { get; set; } = string.Empty;

    public bool EnableTts { get; set; } = false;

    public string TtsEndpointUrl { get; set; } = DefaultTtsEndpointUrl;

    public string TtsModel { get; set; } = DefaultTtsModel;

    public string TtsVoiceMale { get; set; } = "ru_male";

    public string TtsVoiceFemale { get; set; } = "ru_female";

    public string TtsVoiceChild { get; set; } = "ru_child";

    public string TtsVoiceElder { get; set; } = "ru_elder";

    public int TtsTimeoutSeconds { get; set; } = 15;

    public bool EnableStt { get; set; } = false;

    public string SttEndpointUrl { get; set; } = DefaultSttEndpointUrl;

    public string SttModel { get; set; } = DefaultSttModel;

    public int SttPushToTalkVk { get; set; } = DefaultSttPushToTalkVk;

    public int SttMicrophoneDeviceIndex { get; set; } = -1;

    public int SttTimeoutSeconds { get; set; } = 15;

    public string TtsApiKey { get; set; } = string.Empty;

    public string SttApiKey { get; set; } = string.Empty;

    // ---- Gemini Live API (direct bidirectional voice-to-voice over WebSocket) ----

    public bool EnableGeminiLive { get; set; } = false;

    public string GeminiLiveApiKey { get; set; } = string.Empty;

    public string GeminiLiveModel { get; set; } = "gemini-4-live";

    public string GeminiLiveVoiceMale { get; set; } = "Charon";

    public string GeminiLiveVoiceFemale { get; set; } = "Kore";

    public int GeminiLiveTimeoutSeconds { get; set; } = 45;

    /// <summary>
    /// Preferred vocal delivery style hint for voice synthesis / Gemini Live (natural, calm, lively, stern, warm).
    /// </summary>
    public string VoiceOutputEngine { get; set; } = VoiceEngineOff;

    public string VoiceInputEngine { get; set; } = VoiceEngineOff;

    public bool IsAnyVoiceInputEnabled =>
        !string.Equals(NormalizeVoiceInputEngine(VoiceInputEngine), VoiceEngineOff, StringComparison.OrdinalIgnoreCase);

    public bool IsGeminiLiveVoiceOutputEnabled =>
        string.Equals(NormalizeVoiceOutputEngine(VoiceOutputEngine), VoiceEngineGeminiLive, StringComparison.OrdinalIgnoreCase);

    public bool IsHttpTtsOutputEnabled =>
        string.Equals(NormalizeVoiceOutputEngine(VoiceOutputEngine), VoiceEngineHttpTts, StringComparison.OrdinalIgnoreCase);

    public bool IsDirectGeminiLiveInputEnabled =>
        string.Equals(NormalizeVoiceInputEngine(VoiceInputEngine), VoiceEngineGeminiLive, StringComparison.OrdinalIgnoreCase);

    public bool IsWhisperSttInputEnabled =>
        string.Equals(NormalizeVoiceInputEngine(VoiceInputEngine), VoiceEngineWhisperStt, StringComparison.OrdinalIgnoreCase);

    public string VoiceStyle { get; set; } = "natural";

    /// <summary>
    /// Speaking rate multiplier for voice synthesis / Gemini Live (0.6 = slow, 1.0 = normal, 1.5 = fast).
    /// </summary>
    public float VoiceSpeakingRate { get; set; } = 1.0f;

    public string LogLevel { get; set; } = "Info";

    public long MaxLogSizeBytes { get; set; } = 5L * 1024 * 1024;

    // ---- Co-op (Longhouse coop transport) ----

    /// <summary>Master switch for co-op memory synchronization and host-LLM proxying.</summary>
    public bool CoopEnabled { get; set; } = false;

    /// <summary>Co-op role: "Auto" (listen + connect out when configured), "Host" (listen only, authoritative), "Guest" (connect only).</summary>
    public string CoopRole { get; set; } = "Auto";

    /// <summary>Host address a guest connects to (LAN/VPN IP or 127.0.0.1 for same-PC tests).</summary>
    public string CoopHostAddress { get; set; } = "127.0.0.1";

    /// <summary>TCP port for co-op synchronization (host listener).</summary>
    public int CoopHostPort { get; set; } = 47777;

    /// <summary>LLM source for guest dialogues: "Host" (host generates) or "Own" (local endpoint).</summary>
    public string CoopLlmSource { get; set; } = "Host";

    /// <summary>Optional display-name override for this player in co-op memory (empty = in-game name).</summary>
    public string CoopPlayerNameOverride { get; set; } = string.Empty;

    // ---- Autonomous Group NPC Dialogues ----

    /// <summary>Enable autonomous group conversations between nearby NPCs.</summary>
    public bool EnableAutonomousNpcDialogues { get; set; } = false;

    /// <summary>Cooldown interval in seconds between autonomous NPC group dialogues.</summary>
    public int AutonomousDialogueIntervalSeconds { get; set; } = 90;

    /// <summary>Maximum number of NPC participants in a group dialogue (2..5).</summary>
    public int AutonomousDialogueMaxParticipants { get; set; } = 5;

    /// <summary>Radius in meters within which NPCs gather / dialogue is audible.</summary>
    public float AutonomousDialogueRadiusMeters { get; set; } = 12f;

    /// <summary>Virtual-key code to join an active nearby autonomous group dialogue (default 'E' = 0x45, with Alt modifier).</summary>
    public int GroupDialogueJoinKeyVk { get; set; } = DefaultGroupDialogueJoinKeyVk;

    /// <summary>Whether Alt (VK_MENU) must be held together with <see cref="GroupDialogueJoinKeyVk"/> to join a group dialogue.</summary>
    public bool GroupDialogueJoinRequiresAlt { get; set; } = true;

    /// <summary>Provider for autonomous group dialogues: "Default" (primary LLM) or "GeminiLive" (direct Gemini Live voice).</summary>
    public string GroupDialogueProvider { get; set; } = "Default";

    /// <summary>Whether to synthesize voice in autonomous group dialogues (TTS with Gemini Live fallback).</summary>
    public bool GroupDialogueUseVoice { get; set; } = false;

    /// <summary>Enable developer diagnostic dialogue mode ([PC - DEV] button / DEV prefix).</summary>
    public bool EnableDevMode { get; set; } = false;

    /// <summary>Route mod notifications, errors, item transfers, and group dialogue lines to the vanilla in-game chat (Y), with toast fallback outside live gameplay.</summary>
    public bool RouteNotificationsToGameChat { get; set; } = true;

    public List<string> FallbackReplies { get; set; } = CreateDefaultFallbackReplies("ru");

    public static IReadOnlyCollection<LlmProviderPresetInfo> ProviderPresets => PresetMap.Values;

    public static LlmProviderPresetInfo GetPreset(LlmProviderPreset preset) =>
        PresetMap.TryGetValue(preset, out var info)
            ? info
            : throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unknown LLM provider preset.");

    public static CerebrumConfig FromPreset(LlmProviderPreset preset, string? apiKey = null, string? model = null)
    {
        var config = new CerebrumConfig();
        config.ApplyPreset(preset, apiKey, model);
        return config;
    }

    public void ApplyPreset(LlmProviderPreset preset, bool resetModel)
    {
        var info = GetPreset(preset);
        SaveCurrentApiKeyForProvider();
        Provider = preset;
        ApiBaseUrl = info.ApiBaseUrl;
        if (resetModel || string.IsNullOrWhiteSpace(Model))
        {
            Model = info.DefaultModel;
        }

        LoadOrClearApiKeyForProvider(info);
    }

    public void ApplyPreset(LlmProviderPreset preset, string? apiKey = null, string? model = null)
    {
        var info = GetPreset(preset);
        SaveCurrentApiKeyForProvider();
        Provider = preset;
        ApiBaseUrl = info.ApiBaseUrl;
        Model = string.IsNullOrWhiteSpace(model) ? info.DefaultModel : model.Trim();
        if (apiKey is not null)
        {
            var trimmedKey = apiKey.Trim();
            ApiKey = trimmedKey;
            ProviderApiKeys ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ProviderApiKeys[preset.ToString()] = trimmedKey;
        }
        else
        {
            LoadOrClearApiKeyForProvider(info);
        }
    }

    private void SaveCurrentApiKeyForProvider()
    {
        ProviderApiKeys ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var currentKey = (ApiKey ?? string.Empty).Trim();
        if (currentKey.Length > 0)
        {
            ProviderApiKeys[Provider.ToString()] = currentKey;
        }
    }

    private void LoadOrClearApiKeyForProvider(LlmProviderPresetInfo info)
    {
        if (!info.RequiresApiKey)
        {
            ApiKey = string.Empty;
            return;
        }

        if (ProviderApiKeys is not null &&
            ProviderApiKeys.TryGetValue(info.Preset.ToString(), out var storedKey) &&
            !string.IsNullOrWhiteSpace(storedKey))
        {
            ApiKey = storedKey.Trim();
        }
        else
        {
            ApiKey = string.Empty;
        }
    }

    public bool IsAntigravityProvider() =>
        Provider == LlmProviderPreset.Antigravity ||
        (!string.IsNullOrWhiteSpace(ApiBaseUrl) &&
         ApiBaseUrl.Trim().StartsWith(AntigravityApiBaseUrl, StringComparison.OrdinalIgnoreCase));

    public string ResolveGeminiLiveApiKey()
    {
        if (!string.IsNullOrWhiteSpace(GeminiLiveApiKey))
        {
            return GeminiLiveApiKey.Trim();
        }

        if (ProviderApiKeys != null &&
            ProviderApiKeys.TryGetValue(LlmProviderPreset.Gemini.ToString(), out string? saved) &&
            !string.IsNullOrWhiteSpace(saved))
        {
            return saved.Trim();
        }

        if (Provider == LlmProviderPreset.Gemini && !string.IsNullOrWhiteSpace(ApiKey))
        {
            return ApiKey.Trim();
        }

        return string.Empty;
    }

    public string ResolveChatCompletionsUrl() =>
        IsAntigravityProvider()
            ? AntigravityApiBaseUrl
            : ResolveChatCompletionsUrl(ApiBaseUrl);

    public static string ResolveChatCompletionsUrl(string? apiBaseUrl)
    {
        var trimmed = (apiBaseUrl ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            trimmed = DefaultApiBaseUrl;
        }

        if (trimmed.StartsWith(AntigravityApiBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            return AntigravityApiBaseUrl;
        }

        trimmed = trimmed.TrimEnd('/');

        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            var path = uri.AbsolutePath.TrimEnd('/');
            if (string.IsNullOrEmpty(path))
            {
                return $"{trimmed}/v1/chat/completions";
            }

            return $"{trimmed}/chat/completions";
        }

        return $"{trimmed}/chat/completions";
    }

    public CerebrumConfig CloneConfig()
    {
        var json = JsonSerializer.Serialize(this, JsonOptions);
        var cloned = JsonSerializer.Deserialize<CerebrumConfig>(json, JsonOptions) ?? new CerebrumConfig();
        cloned.ProviderApiKeys = new Dictionary<string, string>(
            ProviderApiKeys ?? new Dictionary<string, string>(),
            StringComparer.OrdinalIgnoreCase);
        cloned.ValidateAndNormalize();
        return cloned;
    }

    public CerebrumConfig CreateFallbackConfig()
    {
        var fallbackPresetInfo = GetPreset(FallbackProvider);
        var fallback = CloneConfig();
        fallback.Provider = FallbackProvider;
        fallback.ApiBaseUrl = string.IsNullOrWhiteSpace(FallbackApiBaseUrl)
            ? fallbackPresetInfo.ApiBaseUrl
            : FallbackApiBaseUrl.Trim();
        fallback.ApiKey = (FallbackApiKey ?? string.Empty).Trim();
        fallback.Model = string.IsNullOrWhiteSpace(FallbackModel)
            ? fallbackPresetInfo.DefaultModel
            : FallbackModel.Trim();
        fallback.EnableFallbackProvider = false;
        fallback.ValidateAndNormalize();
        return fallback;
    }

    public string GetFallbackReply(Random? random = null)
    {
        var list = FallbackReplies is { Count: > 0 }
            ? FallbackReplies
            : CreateDefaultFallbackReplies(Language);

        var rng = random ?? Random.Shared;
        return list[rng.Next(list.Count)];
    }

    public void ValidateAndNormalize()
    {
        AntigravityCliPath = (AntigravityCliPath ?? string.Empty).Trim();

        var providerPresetInfo = PresetMap.TryGetValue(Provider, out var providerInfo)
            ? providerInfo
            : PresetMap[LlmProviderPreset.Ollama];

        if (string.IsNullOrWhiteSpace(ApiBaseUrl))
        {
            ApiBaseUrl = providerPresetInfo.ApiBaseUrl;
        }
        else
        {
            ApiBaseUrl = ApiBaseUrl.Trim();
            if (ApiBaseUrl.Equals(AntigravityApiBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                ApiBaseUrl = AntigravityApiBaseUrl;
            }
        }

        ApiKey = (ApiKey ?? string.Empty).Trim();
        var normalizedKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (ProviderApiKeys is not null)
        {
            foreach (var kvp in ProviderApiKeys)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    normalizedKeys[kvp.Key.Trim()] = kvp.Value.Trim();
                }
            }
        }

        if (ApiKey.Length > 0)
        {
            normalizedKeys[Provider.ToString()] = ApiKey;
        }

        ProviderApiKeys = normalizedKeys;

        Model = string.IsNullOrWhiteSpace(Model)
            ? (IsAntigravityProvider() ? DefaultAntigravityModel : providerPresetInfo.DefaultModel)
            : Model.Trim();
        Temperature = Math.Clamp(Temperature, 0f, 2f);
        MaxTokens = Math.Clamp(MaxTokens, 16, 16384);
        if (IsAntigravityProvider())
        {
            if (TimeoutSeconds <= 20)
            {
                TimeoutSeconds = 60;
            }

            if (StreamConnectTimeoutSeconds <= 20)
            {
                StreamConnectTimeoutSeconds = 60;
            }
        }
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 1, 300);
        StreamConnectTimeoutSeconds = Math.Clamp(StreamConnectTimeoutSeconds, 3, 300);
        StreamTotalTimeoutSeconds = Math.Clamp(StreamTotalTimeoutSeconds, StreamConnectTimeoutSeconds, 600);
        MaxPromptContextChars = Math.Max(1024, MaxPromptContextChars);
        Language = string.IsNullOrWhiteSpace(Language) ? "en" : Language.Trim().ToLowerInvariant();
        SlidingWindowTurns = Math.Clamp(SlidingWindowTurns, 1, 100);
        SummaryTriggerTurns = Math.Max(SlidingWindowTurns, SummaryTriggerTurns);
        MaxRetries = Math.Clamp(MaxRetries, 0, 10);
        RetryBaseDelayMs = Math.Clamp(RetryBaseDelayMs, 0, 30000);

        var fallbackPresetInfo = PresetMap.TryGetValue(FallbackProvider, out var info)
            ? info
            : PresetMap[LlmProviderPreset.Ollama];

        FallbackApiBaseUrl = string.IsNullOrWhiteSpace(FallbackApiBaseUrl)
            ? fallbackPresetInfo.ApiBaseUrl
            : FallbackApiBaseUrl.Trim();
        FallbackModel = string.IsNullOrWhiteSpace(FallbackModel)
            ? fallbackPresetInfo.DefaultModel
            : FallbackModel.Trim();
        FallbackApiKey = (FallbackApiKey ?? string.Empty).Trim();
        FallbackModels = (FallbackModels ?? new List<string>())
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        TtsEndpointUrl = string.IsNullOrWhiteSpace(TtsEndpointUrl)
            ? DefaultTtsEndpointUrl
            : TtsEndpointUrl.Trim();
        TtsModel = string.IsNullOrWhiteSpace(TtsModel)
            ? DefaultTtsModel
            : TtsModel.Trim();
        TtsVoiceMale = string.IsNullOrWhiteSpace(TtsVoiceMale) ? "ru_male" : TtsVoiceMale.Trim();
        TtsVoiceFemale = string.IsNullOrWhiteSpace(TtsVoiceFemale) ? "ru_female" : TtsVoiceFemale.Trim();
        TtsVoiceChild = string.IsNullOrWhiteSpace(TtsVoiceChild) ? "ru_child" : TtsVoiceChild.Trim();
        TtsVoiceElder = string.IsNullOrWhiteSpace(TtsVoiceElder) ? "ru_elder" : TtsVoiceElder.Trim();
        TtsTimeoutSeconds = Math.Clamp(TtsTimeoutSeconds, 3, 120);

        SttEndpointUrl = string.IsNullOrWhiteSpace(SttEndpointUrl)
            ? DefaultSttEndpointUrl
            : SttEndpointUrl.Trim();
        SttModel = string.IsNullOrWhiteSpace(SttModel)
            ? DefaultSttModel
            : SttModel.Trim();
        SttMicrophoneDeviceIndex = Math.Max(-1, SttMicrophoneDeviceIndex);
        SttTimeoutSeconds = Math.Clamp(SttTimeoutSeconds, 3, 120);
        TtsApiKey = (TtsApiKey ?? string.Empty).Trim();
        SttApiKey = (SttApiKey ?? string.Empty).Trim();
        GeminiLiveApiKey = (GeminiLiveApiKey ?? string.Empty).Trim();
        GeminiLiveModel = string.IsNullOrWhiteSpace(GeminiLiveModel) ? "gemini-4-live" : GeminiLiveModel.Trim();
        GeminiLiveVoiceMale = string.IsNullOrWhiteSpace(GeminiLiveVoiceMale) ? "Charon" : GeminiLiveVoiceMale.Trim();
        GeminiLiveVoiceFemale = string.IsNullOrWhiteSpace(GeminiLiveVoiceFemale) ? "Kore" : GeminiLiveVoiceFemale.Trim();
        GeminiLiveTimeoutSeconds = Math.Clamp(GeminiLiveTimeoutSeconds, 10, 120);
        VoiceOutputEngine = NormalizeVoiceOutputEngine(VoiceOutputEngine);
        VoiceInputEngine = NormalizeVoiceInputEngine(VoiceInputEngine);
        VoiceStyle = NormalizeCoopChoice(VoiceStyle, "natural", new[] { "natural", "calm", "lively", "stern", "warm", "whisper" });
        VoiceSpeakingRate = Math.Clamp(float.IsFinite(VoiceSpeakingRate) ? VoiceSpeakingRate : 1.0f, 0.6f, 1.5f);
        LogLevel = string.IsNullOrWhiteSpace(LogLevel) ? "Info" : LogLevel.Trim();
        MaxLogSizeBytes = Math.Max(65536L, MaxLogSizeBytes);

        CoopRole = NormalizeCoopChoice(CoopRole, "Auto", new[] { "Auto", "Host", "Guest" });
        CoopLlmSource = NormalizeCoopChoice(CoopLlmSource, "Host", new[] { "Host", "Own" });
        CoopHostAddress = string.IsNullOrWhiteSpace(CoopHostAddress) ? "127.0.0.1" : CoopHostAddress.Trim();
        CoopHostPort = Math.Clamp(CoopHostPort, 1, 65535);
        CoopPlayerNameOverride = (CoopPlayerNameOverride ?? string.Empty).Trim();

        AutonomousDialogueIntervalSeconds = Math.Clamp(AutonomousDialogueIntervalSeconds, 15, 600);
        AutonomousDialogueMaxParticipants = Math.Clamp(AutonomousDialogueMaxParticipants, 2, 5);
        AutonomousDialogueRadiusMeters = Math.Clamp(
            float.IsFinite(AutonomousDialogueRadiusMeters) ? AutonomousDialogueRadiusMeters : 12f,
            3f,
            50f);
        GroupDialogueJoinKeyVk = GroupDialogueJoinKeyVk <= 0 ? DefaultGroupDialogueJoinKeyVk : GroupDialogueJoinKeyVk;
        GroupDialogueProvider = NormalizeCoopChoice(GroupDialogueProvider, "Default", new[] { "Default", "GeminiLive" });

        if (FallbackReplies is null || FallbackReplies.Count == 0)
        {
            FallbackReplies = CreateDefaultFallbackReplies(Language);
        }
    }

    public static string NormalizeVoiceOutputEngine(string? value) =>
        NormalizeCoopChoice(value, VoiceEngineOff, new[] { VoiceEngineOff, VoiceEngineGeminiLive, VoiceEngineHttpTts });

    public static string NormalizeVoiceInputEngine(string? value) =>
        NormalizeCoopChoice(value, VoiceEngineOff, new[] { VoiceEngineOff, VoiceEngineGeminiLive, VoiceEngineWhisperStt });

    private static string NormalizeCoopChoice(string? value, string fallback, IReadOnlyList<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        string trimmed = value.Trim();
        foreach (string candidate in allowed)
        {
            if (string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return fallback;
    }

    public static List<string> CreateDefaultFallbackReplies(string? language)
    {
        if (Localization.CerebrumStrings.IsRussian(language))
        {
            return
            [
                "Прости, путник, мысли мои на миг унеслись прочь. Повтори, о чём ты говорил?",
                "Ветер сегодня в долине сильный — слова сносит. Не расслышал тебя толком.",
                "Долгий день в трудах утомил голову... Скажи ещё раз, мил человек.",
                "Хм... запамятовал, к чему мы вели речь. Повтори, будь добр.",
                "Много забот нынче на дворе, не сразу уловил твои слова."
            ];
        }

        return
        [
            "Forgive me, my thoughts wandered for a moment. Speak again, traveler.",
            "The wind in the valley carries words away today... What were you saying?",
            "A long day's work dulls the mind. Give me a moment and ask once more.",
            "Hmm... I seem to have lost the thread of our talk. Pray, repeat yourself.",
            "May the hearth stay warm, friend, though I barely caught your meaning."
        ];
    }

    public static bool AreDefaultFallbackReplies(IReadOnlyList<string>? replies)
    {
        if (replies is null || replies.Count == 0)
        {
            return true;
        }

        var ruDefaults = CreateDefaultFallbackReplies("ru");
        var enDefaults = CreateDefaultFallbackReplies("en");
        return replies.SequenceEqual(ruDefaults, StringComparer.Ordinal) ||
               replies.SequenceEqual(enDefaults, StringComparer.Ordinal);
    }

    public CerebrumConfig CreateSnapshot() => CloneConfig();

    public static CerebrumConfig CreateDefault()
    {
        var created = new CerebrumConfig();
        created.ValidateAndNormalize();
        return created;
    }

    public static CerebrumConfig LoadOrCreate(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (File.Exists(filePath))
        {
            try
            {
                var json = File.ReadAllText(filePath);
                var loaded = JsonSerializer.Deserialize<CerebrumConfig>(json, JsonOptions) ?? new CerebrumConfig();

                int fileVersion = 0;
                bool hasVoiceOutputEngine = false;
                bool hasVoiceInputEngine = false;
                using (var doc = JsonDocument.Parse(json))
                {
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (string.Equals(prop.Name, nameof(ConfigVersion), StringComparison.OrdinalIgnoreCase) &&
                                prop.Value.ValueKind == JsonValueKind.Number &&
                                prop.Value.TryGetInt32(out var parsedVersion))
                            {
                                fileVersion = parsedVersion;
                            }
                            else if (string.Equals(prop.Name, nameof(VoiceOutputEngine), StringComparison.OrdinalIgnoreCase) &&
                                     prop.Value.ValueKind == JsonValueKind.String)
                            {
                                hasVoiceOutputEngine = true;
                            }
                            else if (string.Equals(prop.Name, nameof(VoiceInputEngine), StringComparison.OrdinalIgnoreCase) &&
                                     prop.Value.ValueKind == JsonValueKind.String)
                            {
                                hasVoiceInputEngine = true;
                            }
                        }
                    }
                }

                bool needsVersionMigration = fileVersion < CurrentConfigVersion;

                if (fileVersion < 2)
                {
                    loaded.CoopEnabled = false;
                    loaded.EnableTts = false;
                    loaded.EnableStt = false;
                }

                if (fileVersion < 3)
                {
                    if (loaded.GroupDialogueJoinKeyVk == LegacyGroupDialoguePlusKeyVk)
                    {
                        loaded.GroupDialogueJoinKeyVk = DefaultGroupDialogueJoinKeyVk;
                        loaded.GroupDialogueJoinRequiresAlt = true;
                    }

                    if (!hasVoiceOutputEngine && !hasVoiceInputEngine)
                    {
                        if (loaded.EnableGeminiLive)
                        {
                            loaded.VoiceInputEngine = VoiceEngineGeminiLive;
                            loaded.VoiceOutputEngine = loaded.EnableTts ? VoiceEngineHttpTts : VoiceEngineGeminiLive;
                        }
                        else
                        {
                            loaded.VoiceOutputEngine = loaded.EnableTts ? VoiceEngineHttpTts : VoiceEngineOff;
                            loaded.VoiceInputEngine = loaded.EnableStt ? VoiceEngineWhisperStt : VoiceEngineOff;
                        }
                    }
                    else
                    {
                        if (!hasVoiceOutputEngine)
                        {
                            loaded.VoiceOutputEngine = loaded.EnableTts
                                ? VoiceEngineHttpTts
                                : (loaded.EnableGeminiLive ? VoiceEngineGeminiLive : VoiceEngineOff);
                        }

                        if (!hasVoiceInputEngine)
                        {
                            loaded.VoiceInputEngine = loaded.EnableGeminiLive
                                ? VoiceEngineGeminiLive
                                : (loaded.EnableStt ? VoiceEngineWhisperStt : VoiceEngineOff);
                        }
                    }
                }

                if (needsVersionMigration)
                {
                    loaded.ConfigVersion = CurrentConfigVersion;
                }

                loaded.ValidateAndNormalize();

                if (needsVersionMigration)
                {
                    try
                    {
                        loaded.Save(filePath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                    {
                        // Best-effort persist of one-time config migration.
                    }
                }

                return loaded;
            }
            catch (JsonException)
            {
                try
                {
                    var backupPath = $"{filePath}.corrupt.{DateTime.UtcNow:yyyyMMdd_HHmmss}";
                    File.Copy(filePath, backupPath, overwrite: true);
                }
                catch
                {
                    // Best-effort backup of corrupt config.
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                return CreateDefault();
            }
        }

        var created = CreateDefault();
        try
        {
            created.Save(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Return valid default config even if file cannot be written right now.
        }

        return created;
    }

    public void Save(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        ValidateAndNormalize();
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(this, JsonOptions);
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Ignore temp cleanup failures.
                }
            }
        }
    }
}
