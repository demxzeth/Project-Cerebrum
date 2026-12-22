using System.Text.RegularExpressions;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Localization;
using Cerebrum.Core.Prompts;
using Xunit;

namespace Cerebrum.Tests;

public sealed class DialoguePromptBuilderTests
{
    private static NpcProfile CreateNpc(string name = "Alwin", string? personality = "Curious and hardworking") =>
        new(
            NpcId: "npc_alwin",
            DisplayName: name,
            RoleOrOccupation: "Farmer",
            Settlement: "Gostovia",
            Affection: 35,
            Mood: 70,
            PersonalityHint: personality);

    private static WorldContext CreateWorld(string season = "Autumn", int year = 2, int day = 3) =>
        new(
            SaveSlotId: "slot_1",
            Season: season,
            Year: year,
            Day: day,
            PlayerName: "Racimir");

    [Fact]
    public void Build_WithPromptCachingEnabled_SplitsStableAndDynamicSystemMessages()
    {
        var config = new CerebrumConfig { EnablePromptCaching = true, Language = "en" };
        var builder = new DialoguePromptBuilder(config);

        var payloadA = builder.Build(CreateNpc("Alwin"), CreateWorld("Spring", 1, 1), null, null, null, "Hello!");
        var payloadB = builder.Build(CreateNpc("Uniegost"), CreateWorld("Winter", 4, 2), null, null, null, "Good evening.");

        Assert.Equal(3, payloadA.Messages.Count);
        Assert.Equal(ChatRole.System, payloadA.Messages[0].Role);
        Assert.Equal(ChatRole.System, payloadA.Messages[1].Role);
        Assert.Equal(ChatRole.User, payloadA.Messages[2].Role);

        // Stable prefix must be identical across different NPCs/worlds for provider prompt caching.
        Assert.Equal(payloadA.Messages[0].Content, payloadB.Messages[0].Content);
        Assert.NotEqual(payloadA.Messages[1].Content, payloadB.Messages[1].Content);
        Assert.Contains("CRITICAL: Always reply STRICTLY in English", payloadA.Messages[0].Content);
        Assert.Contains("Name: Alwin", payloadA.Messages[1].Content);
        Assert.Equal("Hello!", payloadA.Messages[2].Content);
    }

    [Fact]
    public void Build_WithPromptCachingDisabled_MergesIntoSingleSystemMessage()
    {
        var config = new CerebrumConfig { EnablePromptCaching = false, Language = "ru" };
        var builder = new DialoguePromptBuilder(config);

        var payload = builder.Build(CreateNpc(), CreateWorld(), null, null, null, "Привет!");

        Assert.Equal(2, payload.Messages.Count);
        Assert.Equal(ChatRole.System, payload.Messages[0].Role);
        Assert.Equal(ChatRole.User, payload.Messages[1].Role);
        Assert.Contains("CRITICAL: Always reply STRICTLY in Russian", payload.Messages[0].Content);
        Assert.Contains("[Character Profile]", payload.Messages[0].Content);
        Assert.Contains("Name: Alwin", payload.Messages[0].Content);
        Assert.Equal("Привет!", payload.Messages[1].Content);
    }

    [Fact]
    public void Build_InjectsProfileWorldSummaryMemoriesAndSlidingWindow()
    {
        var config = new CerebrumConfig
        {
            EnablePromptCaching = true,
            SlidingWindowTurns = 2,
            MaxPromptContextChars = 32000
        };
        var builder = new DialoguePromptBuilder(config);

        var summary = new ConversationSummary("npc_alwin", "Racimir helped Alwin fix the barn roof.", 10);
        var memories = new List<NpcMemoryFact>
        {
            new(1, "npc_alwin", "m1", "old_favor", "Fixed the fence together", Importance: 9, RecordedDay: 1, DiscussedDay: 2),
            new(2, "npc_alwin", "m2", "new_bow", "Player promised to craft a hunting bow", Importance: 7, RecordedDay: 4, DiscussedDay: null),
            new(3, "npc_alwin", "m3", "wolf_pack", "Saw wolves near the northern creek", Importance: 9, RecordedDay: 5, DiscussedDay: null)
        };

        var now = DateTimeOffset.UtcNow;
        var turns = new List<DialogueTurnRecord>
        {
            new(1, "npc_alwin", "Player", "Oldest turn that should be dropped", 1, "Gostovia", now),
            new(2, "npc_alwin", "Npc", "Second oldest turn that should be dropped", 1, "Gostovia", now),
            new(3, "npc_alwin", "Player", "Did you check the fields?", 2, "Gostovia", now),
            new(4, "npc_alwin", "Npc", "Yes, the rye is almost ready.", 2, "Gostovia", now)
        };

        var payload = builder.Build(CreateNpc(), CreateWorld(), summary, memories, turns, "Need any help today?");

        var dynamicSystem = payload.Messages[1].Content;
        Assert.Contains("Name: Alwin", dynamicSystem);
        Assert.Contains("Role: Farmer", dynamicSystem);
        Assert.Contains("Settlement: Gostovia", dynamicSystem);
        Assert.Contains("Affection: 35 | PlayerRelation: 0 | Mood: 70", dynamicSystem);
        Assert.Contains("Personality: <data>Curious and hardworking</data>", dynamicSystem);
        Assert.Contains("Season: Autumn | Year: 2 | Day: 3", dynamicSystem);
        Assert.Contains("Player Name: Unknown stranger", dynamicSystem);
        Assert.Contains("[Conversation Summary]", dynamicSystem);
        Assert.Contains("Racimir helped Alwin fix the barn roof.", dynamicSystem);

        // Fresh memories must appear before previously discussed memories and be ordered by importance.
        var freshHeaderIndex = dynamicSystem.IndexOf("[Fresh Memories", StringComparison.Ordinal);
        var discussedHeaderIndex = dynamicSystem.IndexOf("[Previously Discussed Memories", StringComparison.Ordinal);
        Assert.True(freshHeaderIndex >= 0);
        Assert.True(discussedHeaderIndex > freshHeaderIndex);

        var m3Index = dynamicSystem.IndexOf("[m3] <data>Saw wolves near the northern creek</data>", StringComparison.Ordinal);
        var m2Index = dynamicSystem.IndexOf("[m2] <data>Player promised to craft a hunting bow</data>", StringComparison.Ordinal);
        var m1Index = dynamicSystem.IndexOf("[m1] <data>Fixed the fence together</data> (discussed day 2)", StringComparison.Ordinal);
        Assert.True(m3Index > freshHeaderIndex && m3Index < m2Index);
        Assert.True(m1Index > discussedHeaderIndex);

        Assert.Equal(3, payload.InjectedMemories.Count);
        Assert.Equal(["m3", "m2", "m1"], payload.InjectedMemories.Select(m => m.ShortUid).ToArray());

        // SlidingWindowTurns = 2 -> only turns 3 and 4 plus current player message.
        Assert.Equal(5, payload.Messages.Count);
        Assert.Equal(ChatRole.User, payload.Messages[2].Role);
        Assert.Equal("Did you check the fields?", payload.Messages[2].Content);
        Assert.Equal(ChatRole.Assistant, payload.Messages[3].Role);
        Assert.Equal("Yes, the rye is almost ready.", payload.Messages[3].Content);
        Assert.Equal(ChatRole.User, payload.Messages[4].Role);
        Assert.Equal("Need any help today?", payload.Messages[4].Content);
    }

    [Fact]
    public void ExtractMentionedMemoryUids_HandlesDuplicatesCaseAndInvalidTags()
    {
        var text = "I still remember the wolves [m2] and the bow [M1], yes truly [m2]! Not a tag: [foo] [m] [m12].";

        var uids = DialoguePromptBuilder.ExtractMentionedMemoryUids(text);

        Assert.Equal(["m2", "m1", "m12"], uids);
        Assert.Empty(DialoguePromptBuilder.ExtractMentionedMemoryUids(null));
        Assert.Empty(DialoguePromptBuilder.ExtractMentionedMemoryUids("Plain reply without tags."));
    }

    [Fact]
    public void StripMemoryRecallMarkers_RemovesTagsAndCleansSpacing()
    {
        var raw = "Ah, thank you for the bow [m1] , friend [m2] !\n  The wolves [m3]  are gone now [m4].  ";

        var stripped = DialoguePromptBuilder.StripMemoryRecallMarkers(raw);

        Assert.Equal("Ah, thank you for the bow, friend!\nThe wolves are gone now.", stripped);
        Assert.Equal(string.Empty, DialoguePromptBuilder.StripMemoryRecallMarkers(null));
        Assert.Equal(string.Empty, DialoguePromptBuilder.StripMemoryRecallMarkers(string.Empty));
    }

    [Fact]
    public void Build_EnforcesMaxPromptContextCharsBudget()
    {
        const int budget = 1400;
        var config = new CerebrumConfig
        {
            EnablePromptCaching = true,
            MaxPromptContextChars = budget,
            SlidingWindowTurns = 10
        };
        var builder = new DialoguePromptBuilder(config);

        var longSummary = new ConversationSummary("npc_alwin", new string('S', 2000), 20);
        var memories = Enumerable.Range(1, 20)
            .Select(i => new NpcMemoryFact(i, "npc_alwin", $"m{i}", $"key_{i}", $"Memory description number {i} " + new string('M', 60), 10 - (i % 5), i, null))
            .ToList();

        var now = DateTimeOffset.UtcNow;
        var turns = Enumerable.Range(1, 10)
            .Select(i => new DialogueTurnRecord(i, "npc_alwin", i % 2 == 1 ? "Player" : "Npc", $"Turn {i}: " + new string('T', 120), i, "Gostovia", now))
            .ToList();

        var payload = builder.Build(CreateNpc(), CreateWorld(), longSummary, memories, turns, "What happened recently?");

        var totalChars = payload.Messages.Sum(m => m.Content.Length);
        Assert.True(totalChars <= budget, $"Expected total prompt chars ({totalChars}) <= budget ({budget}).");
        Assert.True(payload.InjectedMemories.Count < memories.Count);
        Assert.Equal("What happened recently?", payload.Messages[^1].Content);
    }

    [Fact]
    public void PromptTemplates_LoadOrCreate_And_Save_RoundTripWithReadableCyrillic()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_Prompts_" + Guid.NewGuid().ToString("N"));
        try
        {
            var filePath = Path.Combine(tempDir, "prompts.json");

            var created = PromptTemplates.LoadOrCreate(filePath);
            Assert.True(File.Exists(filePath));
            Assert.Contains(PromptTemplates.LanguageInstructionPlaceholder, created.StableSystemPromptTemplate);

            created.StableSystemPromptTemplate = "Ты житель средневековой долины. {language_instruction}";
            created.ToddlerAgeRule = "Малыш (0–5 лет): говори простыми короткими фразами.";
            created.ElderAgeRule = "Старейшина (60+ лет): говори неспешно и мудро.";
            created.Save(filePath);

            var rawJson = File.ReadAllText(filePath);
            Assert.Contains("Ты житель средневековой долины.", rawJson);
            Assert.Contains("Малыш (0–5 лет): говори простыми короткими фразами.", rawJson);
            Assert.DoesNotContain("\\u04", rawJson, StringComparison.OrdinalIgnoreCase);

            var reloaded = PromptTemplates.LoadOrCreate(filePath);
            Assert.Equal(created.StableSystemPromptTemplate, reloaded.StableSystemPromptTemplate);
            Assert.Equal(created.ToddlerAgeRule, reloaded.ToddlerAgeRule);
            Assert.Equal(created.ElderAgeRule, reloaded.ElderAgeRule);

            // Atomic save must not leave .tmp files behind.
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Build_ToddlerAge_IncludesToddlerRuleAndSuppressesAdultPersonalityHint()
    {
        var templates = PromptTemplates.CreateDefault();
        var builder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true }, templates);
        var toddlerNpc = CreateNpc("Marek", personality: "Snob") with { Age = 3 };

        var payload = builder.Build(toddlerNpc, CreateWorld(), null, null, null, "Привет, малыш!");

        var dynamicSystem = payload.Messages[1].Content;
        Assert.Contains("Age: 3", dynamicSystem);
        Assert.Contains($"Age Speech Guidance: {templates.ToddlerAgeRule}", dynamicSystem);
        Assert.DoesNotContain("Personality:", dynamicSystem);
        Assert.DoesNotContain("Snob", dynamicSystem);
    }

    [Theory]
    [InlineData(10, "Child (6-13 years old)")]
    [InlineData(16, "Teenager (14-17 years old)")]
    [InlineData(30, "Adult (18-47 years old)")]
    [InlineData(47, "Adult (18-47 years old)")]
    [InlineData(48, "Elder (48+ years old)")]
    [InlineData(65, "Elder (48+ years old)")]
    public void Build_AgeBrackets_InjectExpectedAgeSpeechGuidanceAndKeepPersonality(int age, string expectedRuleFragment)
    {
        var builder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true });
        var npc = CreateNpc("Alwin", personality: "Snob") with { Age = age };

        var payload = builder.Build(npc, CreateWorld(), null, null, null, "Good day!");

        var dynamicSystem = payload.Messages[1].Content;
        Assert.Contains($"Age: {age}", dynamicSystem);
        Assert.Contains("Age Speech Guidance:", dynamicSystem);
        Assert.Contains(expectedRuleFragment, dynamicSystem);
        Assert.Contains("Personality: <data>Snob</data>", dynamicSystem);
    }

    [Fact]
    public void Build_SupportsCustomPromptTemplatesAndDynamicProvider()
    {
        var config = new CerebrumConfig { EnablePromptCaching = true, EnableToolCalling = false, Language = "en" };

        var staticCustom = new PromptTemplates
        {
            StableSystemPromptTemplate = "Static custom header. {language_instruction}",
            AdultAgeRule = "Custom adult rule."
        };
        var staticBuilder = new DialoguePromptBuilder(config, staticCustom);
        var adultNpc = CreateNpc() with { Age = 28 };

        var staticPayload = staticBuilder.Build(adultNpc, CreateWorld(), null, null, null, "Hello");
        Assert.StartsWith("Static custom header. CRITICAL: Always reply STRICTLY in English", staticPayload.Messages[0].Content);
        Assert.Contains("Age Speech Guidance: Custom adult rule.", staticPayload.Messages[1].Content);

        var activeTemplates = new PromptTemplates
        {
            StableSystemPromptTemplate = "Version 1. {language_instruction}",
            ChildAgeRule = "Child v1 rule."
        };
        var dynamicBuilder = new DialoguePromptBuilder(config, () => activeTemplates);
        var childNpc = CreateNpc("Tomek") with { Age = 9 };

        var firstPayload = dynamicBuilder.Build(childNpc, CreateWorld(), null, null, null, "Hi");
        Assert.StartsWith("Version 1. CRITICAL: Always reply STRICTLY in English", firstPayload.Messages[0].Content);
        Assert.Contains("Age Speech Guidance: Child v1 rule.", firstPayload.Messages[1].Content);

        activeTemplates = new PromptTemplates
        {
            StableSystemPromptTemplate = "Version 2. {language_instruction}",
            ChildAgeRule = "Child v2 rule."
        };

        var secondPayload = dynamicBuilder.Build(childNpc, CreateWorld(), null, null, null, "Hi again");
        Assert.StartsWith("Version 2. CRITICAL: Always reply STRICTLY in English", secondPayload.Messages[0].Content);
        Assert.Contains("Age Speech Guidance: Child v2 rule.", secondPayload.Messages[1].Content);
    }

    [Fact]
    public void Build_InjectsGenderFamilyRelationWorldStateAndRumorsBlock()
    {
        var builder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true });
        var npc = CreateNpc("Dobroniega") with
        {
            Gender = "Female",
            FamilyRelation = "Wife"
        };
        var world = CreateWorld("Winter", 3, 2) with
        {
            TimeOfDay = "Evening",
            Weather = "Snowing"
        };
        var rumors = new List<VillageRumor>
        {
            new(1, "Gostovia", "npc_1", "New tavern opened by the river", Importance: 6, CreatedDay: 5, DecayDays: 7, IsGlobal: false),
            new(2, "Valley", "npc_herald", "Royal herald visited the valley", Importance: 9, CreatedDay: 6, DecayDays: 10, IsGlobal: true),
            new(3, "Gostovia", "npc_2", "Hunter caught a huge wisent", Importance: 4, CreatedDay: 4, DecayDays: 7, IsGlobal: false),
            new(4, "Gostovia", "npc_3", "Minor gossip that should be trimmed by top-3 cap", Importance: 1, CreatedDay: 1, DecayDays: 7, IsGlobal: false)
        };

        var payload = builder.Build(npc, world, null, null, null, "What is new today?", rumors: rumors);

        var dynamicSystem = payload.Messages[1].Content;
        Assert.Contains("Gender: Female", dynamicSystem);
        Assert.Contains("Family Relation: Wife", dynamicSystem);
        Assert.Contains("[World State]", dynamicSystem);
        Assert.Contains("Time of Day: Evening", dynamicSystem);
        Assert.Contains("Weather: Snowing", dynamicSystem);
        Assert.Contains("[Village & Valley Rumors]", dynamicSystem);
        Assert.Contains("- [Global] <data>Royal herald visited the valley</data>", dynamicSystem);
        Assert.Contains("- [Local] <data>New tavern opened by the river</data>", dynamicSystem);
        Assert.Contains("- [Local] <data>Hunter caught a huge wisent</data>", dynamicSystem);
        Assert.DoesNotContain("Minor gossip that should be trimmed", dynamicSystem);
    }

    [Fact]
    public void Build_RespectsPlayerIntroductionThoughtsAndToolCallingDirective()
    {
        var withToolsConfig = new CerebrumConfig { EnablePromptCaching = true, EnableToolCalling = true };
        var builder = new DialoguePromptBuilder(withToolsConfig);

        var strangerNpc = CreateNpc("Alwin");
        var strangerPayload = builder.Build(strangerNpc, CreateWorld(), null, null, null, "Hello!");
        Assert.Contains("adjust_affection", strangerPayload.Messages[0].Content);
        Assert.Contains("remember_player_name", strangerPayload.Messages[0].Content);
        Assert.Contains("Player Name: Unknown stranger", strangerPayload.Messages[1].Content);
        Assert.DoesNotContain("Player Name: Racimir", strangerPayload.Messages[1].Content);

        var knownNpc = strangerNpc with
        {
            KnowsPlayerName = true,
            KnownPlayerName = "Расимир",
            Thoughts = "Reliable neighbor who helped fix the barn."
        };
        var knownPayload = builder.Build(knownNpc, CreateWorld(), null, null, null, "Hi again!");
        Assert.Contains("Player Name: <data>Расимир</data>", knownPayload.Messages[1].Content);
        Assert.DoesNotContain("Unknown stranger", knownPayload.Messages[1].Content);
        Assert.Contains("Internal Thoughts about Player: <data>Reliable neighbor who helped fix the barn.</data>", knownPayload.Messages[1].Content);
    }

    [Fact]
    public void EnglishMode_HasNoCyrillicInPromptOrUiStrings()
    {
        var config = new CerebrumConfig
        {
            Language = "en",
            EnablePromptCaching = true,
            EnableToolCalling = true
        };
        var builder = new DialoguePromptBuilder(config);
        var npc = CreateNpc("Alwin") with { Age = 30 };
        var world = CreateWorld("Spring", 1, 2) with { TimeOfDay = "Morning", Weather = "Clear" };
        var memories = new List<NpcMemoryFact>
        {
            new(1, "npc_alwin", "m1", "barn", "Fixed the barn roof", 7, 1.0, null)
        };
        var rumors = new List<VillageRumor>
        {
            new(1, "Gostovia", "npc_1", "Merchant arrived in Gostovia", 6, 1.0, 7, false)
        };

        var payload = builder.Build(npc, world, null, memories, null, "Good morning!", rumors: rumors);
        foreach (var message in payload.Messages)
        {
            Assert.DoesNotMatch(@"\p{IsCyrillic}", message.Content);
        }

        string[] keys =
        [
            "DialogButtonLabel", "InputPrefix", "GeneratingBase", "VoiceInputStatus",
            "MicErrorStatus", "NoVoiceRecorded", "RecognizingSpeech", "SpeechNotRecognized",
            "SttServerError", "ConfirmActionPrompt", "ActionCancelled", "ActionFailed",
            "InputCancelled", "InputDisabled", "EmptyMessage", "NpcNotRecognizedNote",
            "McmEnableAiDialogue", "McmProvider", "McmLanguage", "McmMicDefaultWindows",
            "ToolInvalidPlayerName", "ToolRememberedName", "ToolSaveNameError",
            "ToolDialogueInactive", "ToolDialogueInvalid", "ToolUnknownAction",
            "ToolExecutionError", "ToolInvalidDelta", "ToolMissingReplyHint",
            "ToolReplyBoxNotFound", "ToolReplyBoxEmpty", "ToolReplyNoMatch",
            "ToolReplySelected", "ToolReplyClickFailed", "InputPromptPlaceholderButton",
            "NpcCardTitle", "NpcCardSkills", "NpcCardNoHistory", "NpcCardHint"
        ];

        foreach (var key in keys)
        {
            var en = CerebrumStrings.Get("en", key);
            var ru = CerebrumStrings.Get("ru", key);
            Assert.False(string.IsNullOrWhiteSpace(en));
            Assert.False(string.IsNullOrWhiteSpace(ru));
            Assert.NotEqual(key, en);
            Assert.DoesNotMatch(@"\p{IsCyrillic}", en);
        }

        // Unknown language falls back to English.
        Assert.Equal(CerebrumStrings.Get("en", "DialogButtonLabel"), CerebrumStrings.Get("de", "DialogButtonLabel"));
    }

    [Fact]
    public void GameDayCalculator_ComputesMonotonicDaysAcrossSeasonsAndYears()
    {
        Assert.Equal(1, GameDayCalculator.ComputeInGameDay(new WorldContext("s", "Spring", 1, 1)));
        Assert.Equal(3, GameDayCalculator.ComputeInGameDay(new WorldContext("s", "Spring", 1, 3)));
        Assert.Equal(4, GameDayCalculator.ComputeInGameDay(new WorldContext("s", "Summer", 1, 1)));
        Assert.Equal(7, GameDayCalculator.ComputeInGameDay(new WorldContext("s", "Autumn", 1, 1)));
        Assert.Equal(10, GameDayCalculator.ComputeInGameDay(new WorldContext("s", "Winter", 1, 1)));
        Assert.Equal(13, GameDayCalculator.ComputeInGameDay(new WorldContext("s", "Spring", 2, 1)));
    }

    [Fact]
    public void Build_UnspecifiedOrValleySettlement_UsesLocalVillageGuidanceInsteadOfValley()
    {
        var builder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true, Language = "en" });

        var valleyNpc = CreateNpc("Sambor") with { Settlement = "Valley" };
        var valleyPayload = builder.Build(valleyNpc, CreateWorld(), null, null, null, "Hello");
        var valleySystem = valleyPayload.Messages[1].Content;
        Assert.Contains("Settlement: Local village (exact name unspecified", valleySystem);
        Assert.Contains("Piastovia", valleySystem);
        Assert.DoesNotContain("Settlement: <data>Valley</data>", valleySystem);

        var gostoviaNpc = CreateNpc("Alwin") with { Settlement = "Gostovia" };
        var gostoviaPayload = builder.Build(gostoviaNpc, CreateWorld(), null, null, null, "Hello");
        Assert.Contains("Settlement: Gostovia", gostoviaPayload.Messages[1].Content);
    }

    [Fact]
    public void Build_UsesConfigSnapshotProviderAndConfigOverride()
    {
        var activeConfig = new CerebrumConfig { Language = "en", EnableToolCalling = false, EnablePromptCaching = true };
        var builder = new DialoguePromptBuilder(
            activeConfig,
            templatesProvider: null,
            configSnapshotProvider: () => activeConfig);

        var first = builder.Build(CreateNpc("Alwin"), CreateWorld(), null, null, null, "Hello");
        Assert.Contains("CRITICAL: Always reply STRICTLY in English", first.Messages[0].Content);
        Assert.DoesNotContain("adjust_affection", first.Messages[0].Content);

        activeConfig = new CerebrumConfig { Language = "ru", EnableToolCalling = true, EnablePromptCaching = true };
        var second = builder.Build(CreateNpc("Alwin"), CreateWorld(), null, null, null, "Привет");
        Assert.Contains("CRITICAL: Always reply STRICTLY in Russian", second.Messages[0].Content);
        Assert.Contains("adjust_affection", second.Messages[0].Content);

        var overrideCfg = new CerebrumConfig { Language = "en", EnableToolCalling = false, EnablePromptCaching = false };
        var overridden = builder.Build(CreateNpc("Alwin"), CreateWorld(), null, null, null, "Hi", configOverride: overrideCfg);
        Assert.Equal(2, overridden.Messages.Count);
        Assert.Contains("CRITICAL: Always reply STRICTLY in English", overridden.Messages[0].Content);
        Assert.DoesNotContain("adjust_affection", overridden.Messages[0].Content);
    }

    [Fact]
    public void Build_DevMode_UsesDiagnosticPromptAndIncludesAllTools()
    {
        var config = new CerebrumConfig
        {
            Language = "ru",
            EnablePromptCaching = true,
            EnableToolCalling = false,
            EnableInventoryAndCoinActions = false,
            EnableCompanionAndMovementActions = false,
            EnableDynamicQuestsAndLoans = false,
            EnableSocialAndProactiveEvents = false
        };
        var builder = new DialoguePromptBuilder(config);
        var npc = CreateNpc("Alwin") with { Age = 25, IsPlayerVillager = false, IsChild = false };

        var payload = builder.Build(
            npc,
            CreateWorld("Spring", 1, 2),
            summary: null,
            memories: null,
            recentTurns: null,
            playerMessage: "Протестируй give_coins amount=10",
            isDevMode: true);

        var systemPrompt = payload.Messages[0].Content;
        Assert.Contains("DEVELOPER DIAGNOSTIC MODE ([PC - DEV])", systemPrompt);
        Assert.Contains("CRITICAL: Always reply STRICTLY in Russian", systemPrompt);
        Assert.Contains("give_coins", systemPrompt);
        Assert.Contains("follow_player", systemPrompt);
        Assert.Contains("assign_workplace", systemPrompt);
        Assert.Contains("conditional_recruit", systemPrompt);
        Assert.Contains("complete_favor_quest", systemPrompt);
        Assert.Contains("repay_loan", systemPrompt);
        Assert.Contains("mentor_heir", systemPrompt);
        Assert.DoesNotContain("Immersive roleplay", systemPrompt);

        var enConfig = new CerebrumConfig
        {
            Language = "en",
            EnablePromptCaching = true,
            EnableToolCalling = false
        };
        var enPayload = builder.Build(
            npc,
            CreateWorld(),
            null,
            null,
            null,
            "Test tool call",
            configOverride: enConfig,
            isDevMode: true);
        Assert.Contains("CRITICAL: Always reply STRICTLY in English", enPayload.Messages[0].Content);
    }

    [Fact]
    public void PromptTemplates_EnsureDefaults_PopulatesBlankDevModeSystemPrompt()
    {
        var templates = PromptTemplates.CreateDefault();
        templates.DevModeSystemPromptTemplate = "   ";

        templates.EnsureDefaults();

        Assert.Contains("DEVELOPER DIAGNOSTIC MODE ([PC - DEV])", templates.DevModeSystemPromptTemplate);
        Assert.Contains(PromptTemplates.LanguageInstructionPlaceholder, templates.DevModeSystemPromptTemplate);
    }

    [Fact]
    public void CerebrumStrings_SubmenuAndDevKeys_ExistInRussianAndEnglish()
    {
        Assert.Equal("[Project Cerebrum]", CerebrumStrings.Get("ru", "MenuButtonLabel"));
        Assert.Equal("[Project Cerebrum]", CerebrumStrings.Get("en", "MenuButtonLabel"));
        Assert.Equal("[PC] - Диалог", CerebrumStrings.Get("ru", "DialogButtonLabel"));
        Assert.Equal("[PC] - Dialogue", CerebrumStrings.Get("en", "DialogButtonLabel"));
        Assert.Equal("[PC - DEV] - Диалог", CerebrumStrings.Get("ru", "DevDialogButtonLabel"));
        Assert.Equal("[PC - DEV] - Dialogue", CerebrumStrings.Get("en", "DevDialogButtonLabel"));
        Assert.Equal("Назад", CerebrumStrings.Get("ru", "BackButtonLabel"));
        Assert.Equal("Back", CerebrumStrings.Get("en", "BackButtonLabel"));
        Assert.Equal("[DEV]: ", CerebrumStrings.Get("ru", "DevInputPrefix"));
        Assert.Equal("[DEV]: ", CerebrumStrings.Get("en", "DevInputPrefix"));
        Assert.DoesNotMatch(@"\p{IsCyrillic}", CerebrumStrings.Get("en", "DevModeEntered"));
    }

    [Fact]
    public void AsideRemark_ExtractAndStreamingPreview_NeverLeakAsideText()
    {
        const string completeReply = "Радогост хмурится.\n\n[ASIDE: BP_NPC_C_2147460726] Ну и важный же нынче день!";
        string visible = DialoguePromptBuilder.ExtractAsideRemark(completeReply, out string? speaker, out string? remark);
        Assert.Equal("Радогост хмурится.", visible);
        Assert.Equal("BP_NPC_C_2147460726", speaker);
        Assert.Equal("Ну и важный же нынче день!", remark);

        const string partialStreaming = "Радогост хмурится.\n[ASIDE: Rad";
        Assert.Equal("Радогост хмурится.", DialoguePromptBuilder.StripAsideRemarkPreview(partialStreaming));
        Assert.Equal("Радогост хмурится.", DialoguePromptBuilder.StripAsideRemarkPreview(completeReply));
    }

    [Fact]
    public void Build_RendersSpouseChildrenAndNearbyPeopleBlocks()
    {
        var builder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true, Language = "en" });
        var npc = CreateNpc("Niesul") with
        {
            PartnerName = "Dobroniega",
            ChildrenNames = ["Wieslaw", "Zdislava"]
        };
        var gameplay = new ActiveGameplayContext(
            NearbyNpcsSummary: "Adelina (Innkeeper), Bolebor (Farmer)");

        var payload = builder.Build(npc, CreateWorld(), null, null, null, "Hello!", gameplayContext: gameplay);
        string dynamicSystem = payload.Messages[1].Content;

        Assert.Contains("Partner/Spouse: Dobroniega", dynamicSystem);
        Assert.Contains("Children: Wieslaw, Zdislava", dynamicSystem);
        Assert.Contains("[People Nearby]", dynamicSystem);
        Assert.Contains("Other people nearby (within ~8m): <data>Adelina (Innkeeper), Bolebor (Farmer)</data>", dynamicSystem);
    }

    [Fact]
    public void CerebrumStrings_ToolNoActiveIncident_LocalizedInRuAndEn()
    {
        string ru = CerebrumStrings.Get("ru", "ToolNoActiveIncident");
        string en = CerebrumStrings.Get("en", "ToolNoActiveIncident");

        Assert.False(string.IsNullOrWhiteSpace(ru));
        Assert.False(string.IsNullOrWhiteSpace(en));
        Assert.NotEqual("ToolNoActiveIncident", ru);
        Assert.NotEqual("ToolNoActiveIncident", en);
        Assert.DoesNotMatch(@"\p{IsCyrillic}", en);
    }

    [Fact]
    public void Build_RendersSkillsAndAffectionMoodAttitudeGuidance()
    {
        var builder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true, Language = "en" });
        var warmNpc = CreateNpc("Adelina") with
        {
            Affection = 75,
            Mood = 40,
            Skills = new Dictionary<string, int>
            {
                ["Extraction"] = 2,
                ["Farming"] = 3,
                ["Diplomacy"] = 1
            }
        };

        var warmPayload = builder.Build(warmNpc, CreateWorld(), null, null, null, "Good morning!");
        string warmDynamic = warmPayload.Messages[1].Content;
        Assert.Contains("Skills (1-10): Extraction 2, Farming 3, Diplomacy 1", warmDynamic);
        Assert.Contains("Attitude Guidance: Warm, kind, and genuinely glad to talk", warmDynamic);

        var grumpyNpc = CreateNpc("Bolebor") with
        {
            Affection = -30,
            Mood = -45
        };

        var grumpyPayload = builder.Build(grumpyNpc, CreateWorld(), null, null, null, "Good morning!");
        string grumpyDynamic = grumpyPayload.Messages[1].Content;
        Assert.Contains("Attitude Guidance: Guarded, irritable, or worn down", grumpyDynamic);
    }

    [Fact]
    public void PromptTemplates_UpgradeFromV1ToV2PreservesCustomAndUpgradesDefault()
    {
        var oldDefault = new PromptTemplates
        {
            TemplateVersion = 1,
            StableSystemPromptTemplate =
                "You are a resident living in the medieval valley of Medieval Dynasty.\n" +
                "Stay strictly in character as a grounded medieval villager, artisan, hunter, farmer, child, or traveler.\n" +
                "Rules:\n" +
                "1. Speak naturally and concisely (1-3 sentences) in first person, matching your occupation, mood, and relationship with the player.\n" +
                "2. Always strictly match your character's age in vocabulary, sentence complexity, worldview, and manners.\n" +
                "3. Never mention AI, prompts, game mechanics, UI, or modern concepts; keep all references faithful to medieval daily life, seasons, crops, crafts, and valley rumors.\n" +
                "4. {language_instruction}\n" +
                "5. Memory tags: facts provided in your context are marked with short tags like [m1], [m2]. Whenever you naturally recall or refer to one of those facts in your reply, include its exact tag (e.g. [m1]) right next to the reference. Tags are stripped before the player sees your speech.\n" +
                "6. Prefer bringing up fresh memories when relevant, and avoid repeating previously discussed memories unless the player asks about them."
        };
        oldDefault.EnsureDefaults();
        Assert.Equal(3, oldDefault.TemplateVersion);
        Assert.Contains("Valley or the Oxbow", oldDefault.StableSystemPromptTemplate);
        Assert.Contains("NEVER an aristocrat or pompous snob", oldDefault.StableSystemPromptTemplate);

        var custom = new PromptTemplates
        {
            TemplateVersion = 1,
            StableSystemPromptTemplate = "Custom player prompt {language_instruction}"
        };
        custom.EnsureDefaults();
        Assert.Equal(3, custom.TemplateVersion);
        Assert.Equal("Custom player prompt {language_instruction}", custom.StableSystemPromptTemplate);
    }

    [Fact]
    public void Build_UnspecifiedOrValleySettlement_IncludesOxbowSettlementsAndCrossMapGuard()
    {
        var builder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true, Language = "en" });
        var npc = CreateNpc("Sambor") with { Settlement = "Valley" };

        var payload = builder.Build(npc, CreateWorld(), null, null, null, "Where are we?");
        var dynamicSystem = payload.Messages[1].Content;

        Assert.Contains("Piastovia", dynamicSystem);
        Assert.Contains("Klonica", dynamicSystem);
        Assert.Contains("Ostoya", dynamicSystem);
        Assert.Contains("Skauki", dynamicSystem);
        Assert.Contains("NEVER guess a town or village name from the other map", dynamicSystem);
    }

    [Fact]
    public void CerebrumStrings_InputPromptPlaceholderButton_IsLocalizedForRuAndEn()
    {
        var ru = CerebrumStrings.Get("ru", "InputPromptPlaceholderButton");
        var en = CerebrumStrings.Get("en", "InputPromptPlaceholderButton");

        Assert.False(string.IsNullOrWhiteSpace(ru));
        Assert.False(string.IsNullOrWhiteSpace(en));
        Assert.NotEqual("InputPromptPlaceholderButton", ru);
        Assert.NotEqual("InputPromptPlaceholderButton", en);
        Assert.Matches(@"\p{IsCyrillic}", ru);
        Assert.DoesNotMatch(@"\p{IsCyrillic}", en);
    }

    [Fact]
    public void PromptTemplates_UpgradeFromV2ToV3PreservesCustomAndUpgradesDefault()
    {
        var v2Default = new PromptTemplates
        {
            TemplateVersion = 2,
            StableSystemPromptTemplate =
                "You are an ordinary villager living in the medieval valley of Medieval Dynasty.\n" +
                "Everyone here is a simple working folk — farmers, woodcutters, hunters, craftsmen, innkeepers, mothers, and children — NEVER an aristocrat or pompous snob (unless explicitly noted in your profile).\n" +
                "Let daily life, seasons, your trade and practical skills, neighbors, family, and the surrounding countryside shape what you notice and say.\n" +
                "Rules:\n" +
                "1. Speak naturally and concisely (1-3 sentences) in first person. Your warmth, friendliness, caution, tiredness, or bluntness comes naturally from your Affection toward the player and your current Mood — some villagers are kind and welcoming, others are guarded or rough around the edges.\n" +
                "2. Always strictly match your character's age in vocabulary, sentence complexity, worldview, and manners.\n" +
                "3. Never mention AI, prompts, game mechanics, UI, or modern concepts; know local life and public valley news within your experience without inventing private facts.\n" +
                "4. {language_instruction}\n" +
                "5. Memory tags: facts provided in your context are marked with short tags like [m1], [m2]. Whenever you naturally recall or refer to one of those facts in your reply, include its exact tag (e.g. [m1]) right next to the reference. Tags are stripped before the player sees your speech.\n" +
                "6. Prefer bringing up fresh memories when relevant, and avoid repeating previously discussed memories unless the player asks about them."
        };

        v2Default.EnsureDefaults();
        Assert.Equal(3, v2Default.TemplateVersion);
        Assert.Contains("Valley or the Oxbow", v2Default.StableSystemPromptTemplate);

        var custom = new PromptTemplates
        {
            TemplateVersion = 2,
            StableSystemPromptTemplate = "My custom v2 prompt {language_instruction}"
        };
        custom.EnsureDefaults();
        Assert.Equal(3, custom.TemplateVersion);
        Assert.Equal("My custom v2 prompt {language_instruction}", custom.StableSystemPromptTemplate);
    }

    [Fact]
    public void Build_WithOxbowRegionMerchantAndRoyalHerald_FormatsSpecializedGuidance()
    {
        var builder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true, Language = "en" });

        var merchantNpc = CreateNpc("Wanda", personality: null) with
        {
            RoleOrOccupation = "Innkeeper",
            Settlement = "Valley",
            IsMerchant = true,
            RelationshipTier = "Trusted Neighbor"
        };
        var oxbowWorld = CreateWorld("Summer", 1, 2) with { RegionName = "Oxbow" };

        var merchantPayload = builder.Build(merchantNpc, oxbowWorld, null, null, null, "What do you sell?");
        var merchantDynamic = merchantPayload.Messages[1].Content;

        Assert.Contains("Role: Innkeeper (Merchant / Trader)", merchantDynamic);
        Assert.Contains("Relationship Tier: Trusted Neighbor", merchantDynamic);
        Assert.Contains("Region: Oxbow", merchantDynamic);
        Assert.Contains("Piastovia", merchantDynamic);
        Assert.Contains("Klonica", merchantDynamic);
        Assert.Contains("Ostoya", merchantDynamic);
        Assert.Contains("Skauki", merchantDynamic);
        Assert.DoesNotContain("Gostovia", merchantDynamic);

        var heraldNpc = CreateNpc("Royal Herald", personality: null) with
        {
            RoleOrOccupation = "Herald",
            IsRoyalHerald = true
        };
        var heraldPayload = builder.Build(heraldNpc, CreateWorld(), null, null, null, "Any decrees?");
        var heraldDynamic = heraldPayload.Messages[1].Content;

        Assert.Contains("[Royal Herald Demeanor]", heraldDynamic);
    }

    [Fact]
    public void Build_PlayerVillagerWithoutKnownName_NeverCallsPlayerStranger()
    {
        var npc = CreateNpc("Radogost") with
        {
            IsPlayerVillager = true,
            KnowsPlayerName = false,
            KnownPlayerName = null
        };

        var ruBuilder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true, Language = "ru" });
        var ruPayload = ruBuilder.Build(npc, CreateWorld(), null, null, null, "Привет!");
        var ruDynamic = ruPayload.Messages[1].Content;
        Assert.Contains("Староста и глава вашей деревни", ruDynamic);
        Assert.DoesNotContain("Player Name: Unknown stranger", ruDynamic);

        var enBuilder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true, Language = "en" });
        var enPayload = enBuilder.Build(npc, CreateWorld(), null, null, null, "Hello!");
        var enDynamic = enPayload.Messages[1].Content;
        Assert.Contains("Elder/leader of your village", enDynamic);
        Assert.DoesNotContain("Player Name: Unknown stranger", enDynamic);
    }

    [Fact]
    public void Build_VillageConditions_IncludesFoodWaterWoodWorkersBuildingsStageAndMissingSummary()
    {
        var builder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true, Language = "en" });
        var npc = CreateNpc("Dobromir") with { IsPlayerVillager = true };
        var gameplay = new ActiveGameplayContext(
            Village: new VillageConditionContext(
                VillageName: "Oakhaven",
                PopulationCount: 120,
                BuildingCount: 157,
                DynastyReputation: 25000,
                IsPlayerVillager: true,
                Alerts: new List<string> { "Low food" },
                FoodStock: 42.5f,
                FoodDemandPerDay: 18.0f,
                WaterStock: 10.0f,
                WaterDemandPerDay: 15.0f,
                WoodStock: 88.0f,
                WoodDemandPerDay: 22.5f,
                TaxOwedCoins: 0,
                TotalWorkers: 119,
                MaxWorkers: 119,
                MaxBuildings: 700,
                DevelopmentStage: "Village",
                MissingSummary: "Barn: no_worker; Pigsty: no_animal"));

        var payload = builder.Build(npc, CreateWorld(), null, null, null, "How is our village?", gameplayContext: gameplay);
        var dynamicSystem = payload.Messages[1].Content;

        Assert.Contains("[Village Conditions]", dynamicSystem);
        Assert.Contains("Village: Oakhaven", dynamicSystem);
        Assert.Contains("Stage: Village", dynamicSystem);
        Assert.Contains("Workers: 119/119", dynamicSystem);
        Assert.Contains("Buildings: 157/700", dynamicSystem);
        Assert.Contains("Food: 42.5 (demand 18/day)", dynamicSystem);
        Assert.Contains("Water: 10 (demand 15/day)", dynamicSystem);
        Assert.Contains("Wood: 88 (demand 22.5/day)", dynamicSystem);
        Assert.Contains("Missing: <data>Barn: no_worker, Pigsty: no_animal</data>", dynamicSystem);
        Assert.Contains("Alerts: <data>Low food</data>", dynamicSystem);
    }

    [Fact]
    public void Build_PlayerVillagerWithKnownName_IncludesLeaderStatusWeatherRuleAndRichVillageTaskHint()
    {
        var ruBuilder = new DialoguePromptBuilder(new CerebrumConfig { EnablePromptCaching = true, Language = "ru", EnableToolCalling = true });
        var npc = CreateNpc("Rajner") with
        {
            IsPlayerVillager = true,
            KnowsPlayerName = true,
            KnownPlayerName = "Олег"
        };
        var world = CreateWorld("Autumn", 4, 2) with { Weather = "Rain", TimeOfDay = "Evening" };

        var ruPayload = ruBuilder.Build(npc, world, null, null, null, "Есть какая работа?");
        string stableSystem = ruPayload.Messages[0].Content;
        string dynamicSystem = ruPayload.Messages[1].Content;

        Assert.Contains("глава и староста твоей деревни", dynamicSystem);
        Assert.Contains("Олег", dynamicSystem);
        Assert.Contains("Weather: Rain", dynamicSystem);
        Assert.Contains("Time of Day: Evening", dynamicSystem);
        Assert.Contains("Always ground remarks about weather, season, and time of day strictly in [World State]", stableSystem);
        Assert.Contains("negative percent = discount for the player", stableSystem);
        Assert.Contains("Even if the village has no deficits", stableSystem);
    }
}
