using Cerebrum.Core.Config;
using Xunit;

namespace Cerebrum.Tests;

public sealed class ConfigTests
{
    [Fact]
    public void CreateSnapshot_IsolatesMutablePropertiesAndDictionaries()
    {
        var original = new CerebrumConfig
        {
            Model = "model-a",
            ApiKey = "secret-a",
            Language = "ru",
            EnableToolCalling = true
        };
        original.ProviderApiKeys["OpenAi"] = "key-1";

        CerebrumConfig snapshot = original.CreateSnapshot();

        original.Model = "model-b";
        original.ApiKey = "secret-b";
        original.Language = "en";
        original.EnableToolCalling = false;
        original.ProviderApiKeys["OpenAi"] = "key-2";
        original.ProviderApiKeys["Groq"] = "key-3";

        Assert.Equal("model-a", snapshot.Model);
        Assert.Equal("secret-a", snapshot.ApiKey);
        Assert.Equal("ru", snapshot.Language);
        Assert.True(snapshot.EnableToolCalling);
        Assert.Equal("key-1", snapshot.ProviderApiKeys["OpenAi"]);
        Assert.False(snapshot.ProviderApiKeys.ContainsKey("Groq"));
    }

    [Fact]
    public void LoadOrCreate_CorruptJson_BacksUpAndReturnsDefaults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cerebrum_cfg_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string configPath = Path.Combine(tempDir, "config.json");

        try
        {
            File.WriteAllText(configPath, "{ invalid json !!!");

            CerebrumConfig loaded = CerebrumConfig.LoadOrCreate(configPath);

            Assert.NotNull(loaded);
            Assert.False(string.IsNullOrWhiteSpace(loaded.Model));
            string[] backups = Directory.GetFiles(tempDir, "config.json.corrupt.*");
            Assert.Single(backups);
            Assert.True(File.Exists(configPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LoadOrCreate_UnreadablePath_ReturnsDefaultsWithoutThrowing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cerebrum_cfg_dir_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            // Passing an existing directory path as the file path triggers UnauthorizedAccessException / IOException.
            CerebrumConfig loaded = CerebrumConfig.LoadOrCreate(tempDir);

            Assert.NotNull(loaded);
            Assert.False(string.IsNullOrWhiteSpace(loaded.Model));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CreateDefault_MatchesUserProfileSettingsWithoutApiKeys()
    {
        CerebrumConfig cfg = CerebrumConfig.CreateDefault();

        Assert.True(cfg.EnableAiDialogue);
        Assert.Equal(LlmProviderPreset.OpenRouter, cfg.Provider);
        Assert.Equal(CerebrumConfig.DefaultOpenRouterApiBaseUrl, cfg.ApiBaseUrl);
        Assert.Equal("z-ai/glm-5.3:free", cfg.Model);
        Assert.Equal(0.7f, cfg.Temperature);
        Assert.Equal(5120, cfg.MaxTokens);
        Assert.Equal(60, cfg.TimeoutSeconds);
        Assert.True(cfg.EnableStreaming);
        Assert.True(cfg.SendStreamOptions);
        Assert.Equal(60, cfg.StreamConnectTimeoutSeconds);
        Assert.Equal(90, cfg.StreamTotalTimeoutSeconds);
        Assert.True(cfg.EnablePromptCaching);
        Assert.True(cfg.EnableToolCalling);
        Assert.True(cfg.EnableInventoryAndCoinActions);
        Assert.True(cfg.EnableCompanionAndMovementActions);
        Assert.True(cfg.EnableDynamicQuestsAndLoans);
        Assert.True(cfg.EnableSocialAndProactiveEvents);
        Assert.True(cfg.EnableAmbientChatter);
        Assert.Equal(32000, cfg.MaxPromptContextChars);
        Assert.Equal("ru", cfg.Language);
        Assert.Equal(10, cfg.SlidingWindowTurns);
        Assert.Equal(14, cfg.SummaryTriggerTurns);
        Assert.Equal(0x09, cfg.FreeTextToggleHotkeyVk);
        Assert.Equal(2, cfg.MaxRetries);
        Assert.Equal(400, cfg.RetryBaseDelayMs);
        Assert.False(cfg.EnableFallbackProvider);
        Assert.Equal(LlmProviderPreset.Ollama, cfg.FallbackProvider);
        Assert.Equal("http://localhost:11434/v1", cfg.FallbackApiBaseUrl);
        Assert.Equal("llama3.1:8b", cfg.FallbackModel);
        Assert.True(cfg.EnableTts);
        Assert.True(cfg.EnableStt);
        Assert.Equal(86, cfg.SttPushToTalkVk);

        // Keys must never be baked into the default configuration.
        Assert.Equal(string.Empty, cfg.ApiKey);
        Assert.Equal(string.Empty, cfg.FallbackApiKey);
        Assert.Equal(string.Empty, cfg.TtsApiKey);
        Assert.Equal(string.Empty, cfg.SttApiKey);
        Assert.Empty(cfg.ProviderApiKeys);
    }

    [Fact]
    public void Save_OverwritesAtomicallyWithoutLeavingTempFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cerebrum_cfg_save_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string configPath = Path.Combine(tempDir, "config.json");

        try
        {
            var cfg = CerebrumConfig.CreateDefault();
            cfg.Model = "first-model";
            cfg.Save(configPath);

            cfg.Model = "second-model";
            cfg.Save(configPath);

            CerebrumConfig reloaded = CerebrumConfig.LoadOrCreate(configPath);
            Assert.Equal("second-model", reloaded.Model);
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
