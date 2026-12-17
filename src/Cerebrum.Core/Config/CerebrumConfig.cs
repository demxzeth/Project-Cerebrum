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
    public const string DefaultModel = "llama3.1:8b";
    public const string DefaultOpenRouterApiBaseUrl = "https://openrouter.ai/api/v1";
    public const string DefaultOpenRouterModel = "z-ai/glm-5.3:free";
    public const string AntigravityApiBaseUrl = "local://agy";
    public const string DefaultAntigravityModel = "gemini-3.8-flash-high";
    public const int DefaultFreeTextToggleHotkeyVk = 0x09; // Tab
    public const string DefaultTtsEndpointUrl = "http://localhost:5002/v1/audio/speech";
    public const string DefaultTtsModel = "piper";
    public const string DefaultSttEndpointUrl = "http://localhost:8080/v1/audio/transcriptions";
    public const string DefaultSttModel = "whisper-1";
    public const int DefaultSttPushToTalkVk = 0x56; // V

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
                "llama3.1:8b",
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
                "gpt-4o-mini",
                RequiresApiKey: true),
            [LlmProviderPreset.DeepSeek] = new(
                LlmProviderPreset.DeepSeek,
                "DeepSeek",
                "https://api.deepseek.com/v1",
                "deepseek-chat",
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
                "llama-3.1-8b-instant",
                RequiresApiKey: true),
            [LlmProviderPreset.Gemini] = new(
                LlmProviderPreset.Gemini,
                "Google Gemini (OpenAI-compatible)",
                "https://generativelanguage.googleapis.com/v1beta/openai",
                "gemini-2.0-flash",
                RequiresApiKey: true),
            [LlmProviderPreset.Antigravity] = new(
                LlmProviderPreset.Antigravity,
                "Antigravity",
                AntigravityApiBaseUrl,
                DefaultAntigravityModel,
                RequiresApiKey: false)
        };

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

    public string Language { get; set; } = "ru";

    public int SlidingWindowTurns { get; set; } = 10;

    public int SummaryTriggerTurns { get; set; } = 14;

    public int FreeTextToggleHotkeyVk { get; set; } = DefaultFreeTextToggleHotkeyVk;

    public int MaxRetries { get; set; } = 2;

    public int RetryBaseDelayMs { get; set; } = 400;

    public bool EnableFallbackProvider { get; set; } = false;

    public LlmProviderPreset FallbackProvider { get; set; } = LlmProviderPreset.Ollama;

    public string FallbackApiBaseUrl { get; set; } = DefaultApiBaseUrl;

    public string FallbackModel { get; set; } = DefaultModel;

    public string FallbackApiKey { get; set; } = string.Empty;

    public bool EnableTts { get; set; } = true;

    public string TtsEndpointUrl { get; set; } = DefaultTtsEndpointUrl;

    public string TtsModel { get; set; } = DefaultTtsModel;

    public string TtsVoiceMale { get; set; } = "ru_male";

    public string TtsVoiceFemale { get; set; } = "ru_female";

    public string TtsVoiceChild { get; set; } = "ru_child";

    public string TtsVoiceElder { get; set; } = "ru_elder";

    public int TtsTimeoutSeconds { get; set; } = 15;

    public bool EnableStt { get; set; } = true;

    public string SttEndpointUrl { get; set; } = DefaultSttEndpointUrl;

    public string SttModel { get; set; } = DefaultSttModel;

    public int SttPushToTalkVk { get; set; } = DefaultSttPushToTalkVk;

    public int SttMicrophoneDeviceIndex { get; set; } = -1;

    public int SttTimeoutSeconds { get; set; } = 15;

    public string TtsApiKey { get; set; } = string.Empty;

    public string SttApiKey { get; set; } = string.Empty;

    public string LogLevel { get; set; } = "Info";

    public long MaxLogSizeBytes { get; set; } = 5L * 1024 * 1024;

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

    public CerebrumConfig CreateFallbackConfig()
    {
        var fallbackPresetInfo = GetPreset(FallbackProvider);
        var fallback = new CerebrumConfig
        {
            EnableAiDialogue = EnableAiDialogue,
            Provider = FallbackProvider,
            ApiBaseUrl = string.IsNullOrWhiteSpace(FallbackApiBaseUrl)
                ? fallbackPresetInfo.ApiBaseUrl
                : FallbackApiBaseUrl.Trim(),
            ApiKey = (FallbackApiKey ?? string.Empty).Trim(),
            ProviderApiKeys = new Dictionary<string, string>(
                ProviderApiKeys ?? new Dictionary<string, string>(),
                StringComparer.OrdinalIgnoreCase),
            AntigravityCliPath = (AntigravityCliPath ?? string.Empty).Trim(),
            AntigravitySkipPermissions = AntigravitySkipPermissions,
            Model = string.IsNullOrWhiteSpace(FallbackModel)
                ? fallbackPresetInfo.DefaultModel
                : FallbackModel.Trim(),
            Temperature = Temperature,
            MaxTokens = MaxTokens,
            TimeoutSeconds = TimeoutSeconds,
            EnableStreaming = EnableStreaming,
            SendStreamOptions = SendStreamOptions,
            StreamConnectTimeoutSeconds = StreamConnectTimeoutSeconds,
            StreamTotalTimeoutSeconds = StreamTotalTimeoutSeconds,
            EnablePromptCaching = EnablePromptCaching,
            EnableToolCalling = EnableToolCalling,
            EnableInventoryAndCoinActions = EnableInventoryAndCoinActions,
            EnableCompanionAndMovementActions = EnableCompanionAndMovementActions,
            EnableDynamicQuestsAndLoans = EnableDynamicQuestsAndLoans,
            EnableSocialAndProactiveEvents = EnableSocialAndProactiveEvents,
            EnableAmbientChatter = EnableAmbientChatter,
            MaxPromptContextChars = MaxPromptContextChars,
            Language = Language,
            SlidingWindowTurns = SlidingWindowTurns,
            SummaryTriggerTurns = SummaryTriggerTurns,
            FreeTextToggleHotkeyVk = FreeTextToggleHotkeyVk,
            MaxRetries = MaxRetries,
            RetryBaseDelayMs = RetryBaseDelayMs,
            EnableFallbackProvider = false,
            FallbackProvider = FallbackProvider,
            FallbackApiBaseUrl = FallbackApiBaseUrl,
            FallbackModel = FallbackModel,
            FallbackApiKey = (FallbackApiKey ?? string.Empty).Trim(),
            EnableTts = EnableTts,
            TtsEndpointUrl = TtsEndpointUrl,
            TtsModel = TtsModel,
            TtsVoiceMale = TtsVoiceMale,
            TtsVoiceFemale = TtsVoiceFemale,
            TtsVoiceChild = TtsVoiceChild,
            TtsVoiceElder = TtsVoiceElder,
            TtsTimeoutSeconds = TtsTimeoutSeconds,
            EnableStt = EnableStt,
            SttEndpointUrl = SttEndpointUrl,
            SttModel = SttModel,
            SttPushToTalkVk = SttPushToTalkVk,
            SttMicrophoneDeviceIndex = SttMicrophoneDeviceIndex,
            SttTimeoutSeconds = SttTimeoutSeconds,
            TtsApiKey = TtsApiKey,
            SttApiKey = SttApiKey,
            LogLevel = LogLevel,
            MaxLogSizeBytes = MaxLogSizeBytes,
            FallbackReplies = FallbackReplies is not null ? [.. FallbackReplies] : CreateDefaultFallbackReplies(Language)
        };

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
        Language = string.IsNullOrWhiteSpace(Language) ? "ru" : Language.Trim().ToLowerInvariant();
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
        LogLevel = string.IsNullOrWhiteSpace(LogLevel) ? "Info" : LogLevel.Trim();
        MaxLogSizeBytes = Math.Max(65536L, MaxLogSizeBytes);

        if (FallbackReplies is null || FallbackReplies.Count == 0)
        {
            FallbackReplies = CreateDefaultFallbackReplies(Language);
        }
    }

    public static List<string> CreateDefaultFallbackReplies(string? language)
    {
        if (!string.IsNullOrWhiteSpace(language) &&
            language.Trim().StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return
            [
                "Forgive me, my thoughts wandered for a moment. Speak again, traveler.",
                "The wind in the valley carries words away today... What were you saying?",
                "A long day's work dulls the mind. Give me a moment and ask once more.",
                "Hmm... I seem to have lost the thread of our talk. Pray, repeat yourself.",
                "May the hearth stay warm, friend, though I barely caught your meaning."
            ];
        }

        return
        [
            "Прости, путник, мысли мои на миг унеслись прочь. Повтори, о чём ты говорил?",
            "Ветер сегодня в долине сильный — слова сносит. Не расслышал тебя толком.",
            "Долгий день в трудах утомил голову... Скажи ещё раз, мил человек.",
            "Хм... запамятовал, к чему мы вели речь. Повтори, будь добр.",
            "Много забот нынче на дворе, не сразу уловил твои слова."
        ];
    }

    public CerebrumConfig CreateSnapshot()
    {
        var snapshot = new CerebrumConfig
        {
            EnableAiDialogue = EnableAiDialogue,
            Provider = Provider,
            ApiBaseUrl = ApiBaseUrl,
            ApiKey = ApiKey,
            ProviderApiKeys = new Dictionary<string, string>(
                ProviderApiKeys ?? new Dictionary<string, string>(),
                StringComparer.OrdinalIgnoreCase),
            AntigravityCliPath = AntigravityCliPath,
            AntigravitySkipPermissions = AntigravitySkipPermissions,
            Model = Model,
            Temperature = Temperature,
            MaxTokens = MaxTokens,
            TimeoutSeconds = TimeoutSeconds,
            EnableStreaming = EnableStreaming,
            SendStreamOptions = SendStreamOptions,
            StreamConnectTimeoutSeconds = StreamConnectTimeoutSeconds,
            StreamTotalTimeoutSeconds = StreamTotalTimeoutSeconds,
            EnablePromptCaching = EnablePromptCaching,
            EnableToolCalling = EnableToolCalling,
            EnableInventoryAndCoinActions = EnableInventoryAndCoinActions,
            EnableCompanionAndMovementActions = EnableCompanionAndMovementActions,
            EnableDynamicQuestsAndLoans = EnableDynamicQuestsAndLoans,
            EnableSocialAndProactiveEvents = EnableSocialAndProactiveEvents,
            EnableAmbientChatter = EnableAmbientChatter,
            MaxPromptContextChars = MaxPromptContextChars,
            Language = Language,
            SlidingWindowTurns = SlidingWindowTurns,
            SummaryTriggerTurns = SummaryTriggerTurns,
            FreeTextToggleHotkeyVk = FreeTextToggleHotkeyVk,
            MaxRetries = MaxRetries,
            RetryBaseDelayMs = RetryBaseDelayMs,
            EnableFallbackProvider = EnableFallbackProvider,
            FallbackProvider = FallbackProvider,
            FallbackApiBaseUrl = FallbackApiBaseUrl,
            FallbackModel = FallbackModel,
            FallbackApiKey = FallbackApiKey,
            EnableTts = EnableTts,
            TtsEndpointUrl = TtsEndpointUrl,
            TtsModel = TtsModel,
            TtsVoiceMale = TtsVoiceMale,
            TtsVoiceFemale = TtsVoiceFemale,
            TtsVoiceChild = TtsVoiceChild,
            TtsVoiceElder = TtsVoiceElder,
            TtsTimeoutSeconds = TtsTimeoutSeconds,
            EnableStt = EnableStt,
            SttEndpointUrl = SttEndpointUrl,
            SttModel = SttModel,
            SttPushToTalkVk = SttPushToTalkVk,
            SttMicrophoneDeviceIndex = SttMicrophoneDeviceIndex,
            SttTimeoutSeconds = SttTimeoutSeconds,
            TtsApiKey = TtsApiKey,
            SttApiKey = SttApiKey,
            LogLevel = LogLevel,
            MaxLogSizeBytes = MaxLogSizeBytes,
            FallbackReplies = FallbackReplies is not null ? [.. FallbackReplies] : CreateDefaultFallbackReplies(Language)
        };

        snapshot.ValidateAndNormalize();
        return snapshot;
    }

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
                loaded.ValidateAndNormalize();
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
        catch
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

            throw;
        }
    }
}
