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
        Assert.Equal("en", cfg.Language);
        Assert.Equal(10, cfg.SlidingWindowTurns);
        Assert.Equal(14, cfg.SummaryTriggerTurns);
        Assert.Equal(0x09, cfg.FreeTextToggleHotkeyVk);
        Assert.Equal(2, cfg.MaxRetries);
        Assert.Equal(400, cfg.RetryBaseDelayMs);
        Assert.False(cfg.EnableFallbackProvider);
        Assert.Equal(LlmProviderPreset.Ollama, cfg.FallbackProvider);
        Assert.Equal("http://localhost:11434/v1", cfg.FallbackApiBaseUrl);
        Assert.Equal("qwen3:8b", cfg.FallbackModel);
        Assert.False(cfg.CoopEnabled);
        Assert.False(cfg.EnableTts);
        Assert.False(cfg.EnableStt);
        Assert.Equal(CerebrumConfig.CurrentConfigVersion, cfg.ConfigVersion);
        Assert.False(cfg.EnableAutonomousNpcDialogues);
        Assert.Equal(90, cfg.AutonomousDialogueIntervalSeconds);
        Assert.Equal(5, cfg.AutonomousDialogueMaxParticipants);
        Assert.Equal(86, cfg.SttPushToTalkVk);

        // Keys must never be baked into the default configuration.
        Assert.Equal(string.Empty, cfg.ApiKey);
        Assert.Equal(string.Empty, cfg.FallbackApiKey);
        Assert.Equal(string.Empty, cfg.TtsApiKey);
        Assert.Equal(string.Empty, cfg.SttApiKey);
        Assert.Empty(cfg.ProviderApiKeys);
    }

    [Fact]
    public void LocalizationDefaults_EnglishByDefaultAndAll18LanguagesSupported()
    {
        var enFallbacks = CerebrumConfig.CreateDefaultFallbackReplies("en");
        var deFallbacks = CerebrumConfig.CreateDefaultFallbackReplies("de");
        var ruFallbacks = CerebrumConfig.CreateDefaultFallbackReplies("ru");

        Assert.All(enFallbacks, line => Assert.DoesNotMatch("[\u0400-\u04FF]", line));
        Assert.All(deFallbacks, line => Assert.DoesNotMatch("[\u0400-\u04FF]", line));
        Assert.All(ruFallbacks, line => Assert.Matches("[\u0400-\u04FF]", line));
        Assert.True(CerebrumConfig.AreDefaultFallbackReplies(enFallbacks));
        Assert.True(CerebrumConfig.AreDefaultFallbackReplies(ruFallbacks));

        string[] supportedCodes =
        [
            "en", "ru", "de", "fr", "es", "pl", "pt-br", "it", "cs",
            "uk", "tr", "hu", "nl", "sv", "ja", "ko", "zh-cn", "zh-tw"
        ];
        foreach (string code in supportedCodes)
        {
            string displayName = Cerebrum.Core.Prompts.DialoguePromptBuilder.ResolveLanguageDisplayName(code);
            string instruction = Cerebrum.Core.Prompts.DialoguePromptBuilder.ResolveLanguageInstruction(code);
            Assert.False(string.IsNullOrWhiteSpace(displayName));
            Assert.Contains(displayName, instruction, StringComparison.OrdinalIgnoreCase);
        }

        // Verify EN prompt has zero Cyrillic leakage even with unspecified Oxbow/Valley settlement.
        var cfg = CerebrumConfig.CreateDefault();
        var builder = new Cerebrum.Core.Prompts.DialoguePromptBuilder(cfg);
        var npc = new Cerebrum.Core.Contracts.NpcProfile("npc_1", "Rajner", "Farmer", "Valley", 0, 50, Age: 55);
        var world = new Cerebrum.Core.Contracts.WorldContext("slot_1", "Autumn", 1, 2, TimeOfDay: "10:00 (Morning)", Weather: "Sunny (18°C)", RegionName: "Oxbow");
        var payload = builder.Build(npc, world, null, null, null, "Hello!");
        string allSystem = string.Join("\n", payload.Messages.Where(m => m.Role == Cerebrum.Core.Contracts.ChatRole.System).Select(m => m.Content));
        Assert.DoesNotMatch("[\u0400-\u04FF]", allSystem);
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

    [Fact]
    public void LoadOrCreate_MigratesLegacyConfigWithoutVersion_ResetsCoopTtsSttOnce()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cerebrum_cfg_mig_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string configPath = Path.Combine(tempDir, "config.json");

        try
        {
            File.WriteAllText(configPath, """
            {
              "Model": "custom-model",
              "CoopEnabled": true,
              "EnableTts": true,
              "EnableStt": true
            }
            """);

            CerebrumConfig migrated = CerebrumConfig.LoadOrCreate(configPath);
            Assert.Equal("custom-model", migrated.Model);
            Assert.Equal(CerebrumConfig.CurrentConfigVersion, migrated.ConfigVersion);
            Assert.False(migrated.CoopEnabled);
            Assert.False(migrated.EnableTts);
            Assert.False(migrated.EnableStt);

            // Re-enabling after migration must persist across subsequent loads.
            migrated.CoopEnabled = true;
            migrated.EnableTts = true;
            migrated.EnableStt = true;
            migrated.Save(configPath);

            CerebrumConfig reloaded = CerebrumConfig.LoadOrCreate(configPath);
            Assert.Equal(CerebrumConfig.CurrentConfigVersion, reloaded.ConfigVersion);
            Assert.True(reloaded.CoopEnabled);
            Assert.True(reloaded.EnableTts);
            Assert.True(reloaded.EnableStt);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CreateSnapshot_And_CloneConfig_PreserveAllFieldsAndIsolateCollections()
    {
        var original = CerebrumConfig.CreateDefault();
        original.Model = "clone-model";
        original.EnableAutonomousNpcDialogues = true;
        original.AutonomousDialogueMaxParticipants = 4;
        original.AutonomousDialogueIntervalSeconds = 120;
        original.FallbackModels.Add("fallback-a");
        original.ProviderApiKeys["Gemini"] = "gemini-key-1";

        CerebrumConfig snapshot = original.CreateSnapshot();
        CerebrumConfig fallbackClone = original.CreateFallbackConfig();

        original.Model = "mutated";
        original.FallbackModels.Add("fallback-b");
        original.ProviderApiKeys["Gemini"] = "mutated-key";

        Assert.Equal("clone-model", snapshot.Model);
        Assert.True(snapshot.EnableAutonomousNpcDialogues);
        Assert.Equal(4, snapshot.AutonomousDialogueMaxParticipants);
        Assert.Equal(120, snapshot.AutonomousDialogueIntervalSeconds);
        Assert.Equal(["fallback-a"], snapshot.FallbackModels);
        Assert.Equal("gemini-key-1", snapshot.ProviderApiKeys["Gemini"]);

        Assert.Equal(original.FallbackModel, fallbackClone.Model);
        Assert.Equal(original.FallbackProvider, fallbackClone.Provider);
    }

    [Fact]
    public void LoadOrCreate_MigratesV2ToV3_AltEAndSplitVoiceEngines()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cerebrum_cfg_v3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string configPath = Path.Combine(tempDir, "config.json");

        try
        {
            File.WriteAllText(configPath, """
            {
              "ConfigVersion": 2,
              "GroupDialogueJoinKeyVk": 187,
              "GroupDialogueJoinRequiresAlt": false,
              "EnableGeminiLive": true,
              "EnableTts": false,
              "EnableStt": false
            }
            """);

            CerebrumConfig migrated = CerebrumConfig.LoadOrCreate(configPath);
            Assert.Equal(3, migrated.ConfigVersion);
            Assert.Equal(0x45, migrated.GroupDialogueJoinKeyVk);
            Assert.True(migrated.GroupDialogueJoinRequiresAlt);
            Assert.Equal(CerebrumConfig.VoiceEngineGeminiLive, migrated.VoiceOutputEngine);
            Assert.Equal(CerebrumConfig.VoiceEngineGeminiLive, migrated.VoiceInputEngine);
            Assert.True(migrated.IsAnyVoiceInputEnabled);
            Assert.True(migrated.IsGeminiLiveVoiceOutputEnabled);
            Assert.True(migrated.IsDirectGeminiLiveInputEnabled);
            Assert.False(migrated.IsHttpTtsOutputEnabled);
            Assert.False(migrated.IsWhisperSttInputEnabled);

            CerebrumConfig fresh = CerebrumConfig.CreateDefault();
            Assert.Equal(3, fresh.ConfigVersion);
            Assert.Equal(CerebrumConfig.VoiceEngineOff, fresh.VoiceOutputEngine);
            Assert.Equal(CerebrumConfig.VoiceEngineOff, fresh.VoiceInputEngine);
            Assert.Equal(0x45, fresh.GroupDialogueJoinKeyVk);
            Assert.True(fresh.GroupDialogueJoinRequiresAlt);
            Assert.False(fresh.EnableDevMode);
            Assert.Equal("qwen3:8b", CerebrumConfig.GetPreset(LlmProviderPreset.Ollama).DefaultModel);
            Assert.Equal("gpt-6.1-sol", CerebrumConfig.GetPreset(LlmProviderPreset.OpenAi).DefaultModel);
            Assert.Equal("deepseek-flash", CerebrumConfig.GetPreset(LlmProviderPreset.DeepSeek).DefaultModel);
            Assert.Equal("z-ai/glm-5.3:free", CerebrumConfig.GetPreset(LlmProviderPreset.OpenRouter).DefaultModel);
            Assert.Equal("openai/gpt-oss-120b", CerebrumConfig.GetPreset(LlmProviderPreset.Groq).DefaultModel);
            Assert.Equal("gemini-4-hydrogen", CerebrumConfig.GetPreset(LlmProviderPreset.Gemini).DefaultModel);
            Assert.Equal("gemini-4-hydrogen-low", CerebrumConfig.GetPreset(LlmProviderPreset.Antigravity).DefaultModel);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
