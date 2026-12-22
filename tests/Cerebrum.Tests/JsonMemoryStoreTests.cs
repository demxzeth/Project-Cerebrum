using Cerebrum.Core.Contracts;
using Cerebrum.Core.Memory;
using Xunit;

namespace Cerebrum.Tests;

public sealed class JsonMemoryStoreTests : IDisposable
{
    private readonly string _tempDir;

    public JsonMemoryStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_JsonMemory_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private string CreateSaveDir(string slotName) => Path.Combine(_tempDir, slotName);

    [Fact]
    public void Initialize_CreatesCampaignJsonAndIsIdempotentAcrossReopen()
    {
        var saveDir = CreateSaveDir("slot_init");

        using (var store = new JsonMemoryStore())
        {
            store.Initialize(saveDir, "campaign_alpha", "Racimir");

            Assert.True(store.IsInitialized);
            Assert.Equal(Path.GetFullPath(saveDir), store.SaveDirectory);
            Assert.Equal("campaign_alpha", store.CampaignId);
            Assert.True(File.Exists(Path.Combine(saveDir, MemoryPathResolver.CampaignFileName)));
            Assert.True(Directory.Exists(Path.Combine(saveDir, NpcDossierStore.NpcsDirectoryName)));

            store.AppendTurn("npc_1", "Player", "Привет, сосед!", 1.0, "Gostovia");
        }

        using (var reopened = new JsonMemoryStore())
        {
            reopened.Initialize(saveDir, "campaign_alpha", "Racimir");
            var turns = reopened.GetRecentTurns("npc_1", 10);
            Assert.Single(turns);
            Assert.Equal("Привет, сосед!", turns[0].MessageText);
        }

        var campaignJson = File.ReadAllText(Path.Combine(saveDir, MemoryPathResolver.CampaignFileName));
        Assert.Contains("campaign_alpha", campaignJson);
        Assert.Contains("Racimir", campaignJson);
    }

    [Fact]
    public void AppendTurn_GetRecentTurns_And_GetTurnCount_ReturnChronologicalOrderPerNpc()
    {
        var saveDir = CreateSaveDir("turns");
        using var store = new JsonMemoryStore();
        store.Initialize(saveDir, "slot_1");

        store.AppendTurn("npc_alwin", "Player", "First message", 1.0, "Gostovia");
        store.AppendTurn("npc_alwin", "Npc", "Second message", 1.1, "Gostovia");
        store.AppendTurn("npc_other", "Player", "Other NPC message", 1.2, "Denica");
        store.AppendTurn("npc_alwin", "Player", "Third message", 1.3, "Gostovia");
        store.AppendTurn("npc_alwin", "Npc", "Fourth message", 1.4, null);

        Assert.Equal(4, store.GetTurnCount("npc_alwin"));
        Assert.Equal(1, store.GetTurnCount("npc_other"));
        Assert.Equal(0, store.GetTurnCount("npc_unknown_other"));
        Assert.Empty(store.GetRecentTurns("npc_alwin", 0));

        var recentTwo = store.GetRecentTurns("npc_alwin", 2);
        Assert.Equal(2, recentTwo.Count);
        Assert.Equal("Third message", recentTwo[0].MessageText);
        Assert.Equal("Player", recentTwo[0].SpeakerType);
        Assert.Equal("Gostovia", recentTwo[0].LocationId);
        Assert.Equal("Fourth message", recentTwo[1].MessageText);
        Assert.Equal("Npc", recentTwo[1].SpeakerType);
        Assert.Null(recentTwo[1].LocationId);
        Assert.True(recentTwo[0].Id < recentTwo[1].Id);
    }

    [Fact]
    public void UpsertSummary_And_GetSummary_InsertUpdateAndPersist()
    {
        var saveDir = CreateSaveDir("summary");
        using (var store = new JsonMemoryStore())
        {
            store.Initialize(saveDir, "slot_1");
            Assert.Null(store.GetSummary("npc_alwin"));

            store.UpsertSummary("npc_alwin", "Initial summary of talks.", 8);
            var first = store.GetSummary("npc_alwin");
            Assert.NotNull(first);
            Assert.Equal("npc_alwin", first!.NpcId);
            Assert.Equal("Initial summary of talks.", first.SummaryText);
            Assert.Equal(8, first.LastUpdatedTurn);

            store.UpsertSummary("npc_alwin", "Updated rolling summary.", 16);
        }

        using (var reopened = new JsonMemoryStore())
        {
            reopened.Initialize(saveDir, "slot_1");
            var updated = reopened.GetSummary("npc_alwin");
            Assert.NotNull(updated);
            Assert.Equal("Updated rolling summary.", updated!.SummaryText);
            Assert.Equal(16, updated.LastUpdatedTurn);
        }
    }

    [Fact]
    public void AddMemoryFact_GetMemories_And_MarkMemoriesDiscussed_WorkCorrectly()
    {
        var saveDir = CreateSaveDir("memories");
        using var store = new JsonMemoryStore();
        store.Initialize(saveDir, "slot_1");

        var m1 = store.AddMemoryFact("npc_alwin", "met_at_barn", "Met near the barn", importance: 4, recordedDay: 1.0);
        var m2 = store.AddMemoryFact("npc_alwin", "gifted_axe", "Player gifted an iron axe", importance: 15, recordedDay: 2.0);
        var m3 = store.AddMemoryFact("npc_alwin", "wolf_hunt", "Hunted wolves together", importance: 0, recordedDay: 3.0);
        var otherM1 = store.AddMemoryFact("npc_uniegost", "paid_tax", "Player paid spring taxes", importance: 8, recordedDay: 1.0);

        Assert.Equal("m1", m1.ShortUid);
        Assert.Equal("m2", m2.ShortUid);
        Assert.Equal(10, m2.Importance);
        Assert.Equal("m3", m3.ShortUid);
        Assert.Equal(1, m3.Importance);
        Assert.Equal("m1", otherM1.ShortUid);

        store.MarkMemoriesDiscussed("npc_alwin", ["m1", " m1 ", "", "m3"], discussedDay: 4.5);

        var memories = store.GetMemories("npc_alwin", limit: 10);
        Assert.Equal(3, memories.Count);
        Assert.Equal(["m2", "m1", "m3"], memories.Select(m => m.ShortUid).ToArray());
        Assert.Null(memories[0].DiscussedDay);
        Assert.Equal(4.5, memories[1].DiscussedDay);
        Assert.Equal(4.5, memories[2].DiscussedDay);

        var otherMemories = store.GetMemories("npc_uniegost");
        Assert.Single(otherMemories);
        Assert.Null(otherMemories[0].DiscussedDay);
    }

    [Fact]
    public void AddRumor_And_GetActiveRumors_FiltersBySettlementDecayAndDeduplicates()
    {
        var saveDir = CreateSaveDir("rumors");
        using (var store = new JsonMemoryStore())
        {
            store.Initialize(saveDir, "slot_1");

            var local1 = store.AddRumor("Gostovia", "npc_alwin", "Wolves spotted near the mill", importance: 6, createdDay: 5, decayDays: 7, isGlobal: false);
            var duplicate = store.AddRumor("gostovia", "npc_other", "WOLVES SPOTTED NEAR THE MILL", importance: 9, createdDay: 6, decayDays: 7, isGlobal: false);
            Assert.Equal(local1.Id, duplicate.Id);

            store.AddRumor("Gostovia", "npc_alwin", "Old festival gossip", importance: 8, createdDay: 1, decayDays: 3, isGlobal: false);
            store.AddRumor("Denica", "npc_denica", "Denica tailor needs linen", importance: 9, createdDay: 8, decayDays: 7, isGlobal: false);
            store.AddRumor("Valley", "npc_herald", "King declared a tax break", importance: 10, createdDay: 7, decayDays: 10, isGlobal: true);
        }

        Assert.True(File.Exists(Path.Combine(saveDir, MemoryPathResolver.RumorsFileName)));

        using var reopened = new JsonMemoryStore();
        reopened.Initialize(saveDir, "slot_1");

        var gostoviaRumors = reopened.GetActiveRumors("gostovia", currentInGameDay: 10, limit: 5);
        Assert.Equal(2, gostoviaRumors.Count);
        Assert.Equal("King declared a tax break", gostoviaRumors[0].Summary);
        Assert.True(gostoviaRumors[0].IsGlobal);
        Assert.Equal("Wolves spotted near the mill", gostoviaRumors[1].Summary);

        var allActive = reopened.GetActiveRumors(null, currentInGameDay: 10, limit: 5);
        Assert.Equal(3, allActive.Count);
    }

    [Fact]
    public void IsolatesDifferentSaveSlotsOnDisk()
    {
        var slot1Dir = MemoryPathResolver.ResolveSaveDirectory(_tempDir, "SaveSlot_A");
        var slot2Dir = MemoryPathResolver.ResolveSaveDirectory(_tempDir, "SaveSlot_B");

        using (var store1 = new JsonMemoryStore())
        {
            store1.Initialize(slot1Dir, "SaveSlot_A");
            store1.AppendTurn("npc_alwin", "Player", "Slot A turn", 1.0);
        }

        using (var store2 = new JsonMemoryStore())
        {
            store2.Initialize(slot2Dir, "SaveSlot_B");
            Assert.Equal(0, store2.GetTurnCount("npc_alwin"));
            store2.AppendTurn("npc_alwin", "Player", "Slot B turn", 1.0);
        }

        using var verify1 = new JsonMemoryStore();
        verify1.Initialize(slot1Dir, "SaveSlot_A");
        Assert.Equal("Slot A turn", verify1.GetRecentTurns("npc_alwin", 5)[0].MessageText);
    }

    [Theory]
    [InlineData("npc_unknown")]
    [InlineData("NPC_UNKNOWN")]
    [InlineData("")]
    [InlineData("   ")]
    public void EphemeralNpc_DoesNotPersistFilesOrHistory(string ephemeralNpcId)
    {
        var saveDir = CreateSaveDir("ephemeral_" + Guid.NewGuid().ToString("N"));
        using var memoryStore = new JsonMemoryStore();
        memoryStore.Initialize(saveDir, "slot_1");

        memoryStore.AppendTurn(ephemeralNpcId, "Player", "Hello?", 1.0, "Gostovia");
        memoryStore.UpsertSummary(ephemeralNpcId, "Should not persist", 5);
        var fact = memoryStore.AddMemoryFact(ephemeralNpcId, "key", "Should not persist", 8, 1.0);
        memoryStore.MarkMemoriesDiscussed(ephemeralNpcId, ["m1"], 2.0);

        Assert.Equal(0, memoryStore.GetTurnCount(ephemeralNpcId));
        Assert.Empty(memoryStore.GetRecentTurns(ephemeralNpcId, 10));
        Assert.Null(memoryStore.GetSummary(ephemeralNpcId));
        Assert.Empty(memoryStore.GetMemories(ephemeralNpcId, 10));
        Assert.Equal("m0", fact.ShortUid);

        var dossierStore = new NpcDossierStore(saveDir);
        var profile = new NpcProfile(ephemeralNpcId, "Stranger");
        var loaded = dossierStore.LoadOrCreate(profile);
        Assert.Equal(ephemeralNpcId, loaded.NpcId);

        dossierStore.Save(loaded);
        var intro = dossierStore.RecordIntroduction(ephemeralNpcId, "Racimir");
        Assert.Equal("Racimir", intro.KnownPlayerName);
        dossierStore.SyncFromMemoryStore(profile, memoryStore, thoughts: "Should not persist");

        var npcsDir = Path.Combine(saveDir, NpcDossierStore.NpcsDirectoryName);
        if (Directory.Exists(npcsDir))
        {
            Assert.Empty(Directory.GetFiles(npcsDir, "*.json"));
        }
    }

    [Theory]
    [InlineData(null, "default")]
    [InlineData("", "default")]
    [InlineData("   ", "default")]
    [InlineData("..", "default")]
    [InlineData("../..", "default")]
    [InlineData("../../etc/passwd", "etc_passwd")]
    [InlineData("..\\..\\Windows\\System32", "Windows_System32")]
    [InlineData("save:slot*1?<>|", "save_slot_1")]
    [InlineData("CON", "slot_CON")]
    [InlineData("nul.txt", "slot_nul.txt")]
    [InlineData("Save_Slot-01", "Save_Slot-01")]
    public void MemoryPathResolver_SanitizeSaveSlotId_ProtectsAgainstTraversalAndInvalidNames(string? raw, string expected)
    {
        var sanitized = MemoryPathResolver.SanitizeSaveSlotId(raw);

        Assert.Equal(expected, sanitized);
        Assert.DoesNotContain("..", sanitized);
        Assert.DoesNotContain('/', sanitized);
        Assert.DoesNotContain('\\', sanitized);
    }

    [Fact]
    public void MemoryPathResolver_ResolveDatabasePath_ReturnsCampaignJsonWithinSavesRoot()
    {
        var dbPath = MemoryPathResolver.ResolveDatabasePath(_tempDir, "../../../evil_slot");
        var expectedSavesRoot = Path.GetFullPath(Path.Combine(_tempDir, MemoryPathResolver.SavesDirectoryName));

        Assert.StartsWith(expectedSavesRoot, dbPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("save_evil_slot", MemoryPathResolver.CampaignFileName), dbPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MemorySummarizer_ShouldSummarize_And_UpdatesSummaryFactsAndRumors()
    {
        var saveDir = CreateSaveDir("summarizer_ok");
        using var store = new JsonMemoryStore();
        store.Initialize(saveDir, "slot_1");

        const string npcId = "npc_alwin";
        for (var i = 1; i <= 5; i++)
        {
            store.AppendTurn(npcId, i % 2 == 1 ? "Player" : "Npc", $"Dialogue line {i}", i, "Gostovia");
        }

        var llmResponse = """
            SUMMARY:
            Racimir and Alwin discussed the spring planting and agreed to trade grain for tools.
            FACTS:
            - grain_trade | Agreed to trade grain for farming tools | 8
            - barn_repair | Alwin needs planks to repair the barn roof | 6
            GLOBAL_RUMOR: A traveling merchant caravan arrived in the valley.
            """;

        using var fakeLlm = new FakeLlmClient(_ => Task.FromResult(new LlmCompletionResult(llmResponse)));
        using var summarizer = new MemorySummarizer(
            store,
            fakeLlm,
            summaryTriggerTurns: 6,
            keepRecentTurns: 2,
            extractMemoryFacts: true);

        Assert.False(summarizer.ShouldSummarize(npcId));
        Assert.False(await summarizer.TrySummarizeIfNeededAsync(npcId, "Alwin", currentInGameDay: 5));
        Assert.Equal(0, fakeLlm.CallCount);

        store.AppendTurn(npcId, "Npc", "Dialogue line 6", 6, "Gostovia");
        Assert.True(summarizer.ShouldSummarize(npcId));

        var summarized = await summarizer.TrySummarizeIfNeededAsync(npcId, "Alwin", currentInGameDay: 6, settlement: "Gostovia");
        Assert.True(summarized);
        Assert.Equal(1, fakeLlm.CallCount);

        var savedSummary = store.GetSummary(npcId);
        Assert.NotNull(savedSummary);
        Assert.Contains("trade grain for tools", savedSummary!.SummaryText);
        Assert.Equal(4, savedSummary.LastUpdatedTurn);

        var memories = store.GetMemories(npcId);
        Assert.Equal(2, memories.Count);
        Assert.Contains(memories, m => m.FactKey == "grain_trade" && m.Importance == 8);

        var rumors = store.GetActiveRumors("Denica", currentInGameDay: 10, limit: 3);
        Assert.Single(rumors);
        Assert.True(rumors[0].IsGlobal);
        Assert.Contains("merchant caravan", rumors[0].Summary);
    }

    [Fact]
    public async Task MemorySummarizer_RespectsSessionValidityCancellationAndDispose()
    {
        var saveDir = CreateSaveDir("summarizer_guards");
        using var store = new JsonMemoryStore();
        store.Initialize(saveDir, "slot_1");

        const string npcId = "npc_alwin";
        for (var i = 1; i <= 4; i++)
        {
            store.AppendTurn(npcId, i % 2 == 1 ? "Player" : "Npc", $"Line {i}", i);
        }

        var sessionValid = true;
        using var fakeLlm = new FakeLlmClient(_ =>
        {
            sessionValid = false; // Simulate save-slot switch while LLM call is in flight.
            return Task.FromResult(new LlmCompletionResult("SUMMARY:\nStale session summary.\nFACTS:\n- stale_fact | Should not save | 5"));
        });

        using var summarizer = new MemorySummarizer(store, fakeLlm, summaryTriggerTurns: 4, keepRecentTurns: 1);

        // Stale session must not persist summary or facts.
        var staleResult = await summarizer.TrySummarizeIfNeededAsync(
            npcId,
            "Alwin",
            currentInGameDay: 4,
            isSessionStillValid: () => sessionValid);
        Assert.False(staleResult);
        Assert.Null(store.GetSummary(npcId));
        Assert.Empty(store.GetMemories(npcId));

        // External cancellation returns false without writing.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelledResult = await summarizer.TrySummarizeIfNeededAsync(npcId, "Alwin", 4, cts.Token);
        Assert.False(cancelledResult);

        // After Dispose, ShouldSummarize is false and TriggerBackgroundSummarization is a no-op.
        summarizer.Dispose();
        Assert.False(summarizer.ShouldSummarize(npcId));
        var callsBefore = fakeLlm.CallCount;
        summarizer.TriggerBackgroundSummarization(npcId, "Alwin", 4);
        await Task.Delay(50);
        Assert.Equal(callsBefore, fakeLlm.CallCount);
        Assert.False(await summarizer.TrySummarizeIfNeededAsync(npcId, "Alwin", 4));
    }

    [Fact]
    public async Task MemorySummarizer_WorksAfterMoreThan100Turns_And_UpsertSummaryUpdatesThoughts()
    {
        var saveDir = CreateSaveDir("summarizer_over100");
        using var store = new JsonMemoryStore();
        store.Initialize(saveDir, "slot_1");

        const string npcId = "npc_alwin";
        for (var i = 1; i <= 112; i++)
        {
            store.AppendTurn(npcId, i % 2 == 1 ? "Player" : "Npc", $"Turn {i}", i, "Gostovia");
        }

        store.UpsertSummary(npcId, "Earlier talks up to turn 100.", 100);
        var dossierStore = new NpcDossierStore(saveDir);
        Assert.Equal("Earlier talks up to turn 100.", dossierStore.LoadOrCreate(new NpcProfile(npcId, "Alwin")).Thoughts);

        using var fakeLlm = new FakeLlmClient(_ => Task.FromResult(
            new LlmCompletionResult("SUMMARY:\nUpdated summary past 100 turns.\nFACTS:\nNONE")));
        using var summarizer = new MemorySummarizer(store, fakeLlm, summaryTriggerTurns: 10, keepRecentTurns: 4);

        Assert.True(summarizer.ShouldSummarize(npcId));
        var ok = await summarizer.TrySummarizeIfNeededAsync(npcId, "Alwin", currentInGameDay: 112);

        Assert.True(ok);
        var summary = store.GetSummary(npcId);
        Assert.NotNull(summary);
        Assert.Equal(108, summary!.LastUpdatedTurn);
        Assert.Equal("Updated summary past 100 turns.", summary.SummaryText);
        Assert.Equal("Updated summary past 100 turns.", dossierStore.LoadOrCreate(new NpcProfile(npcId, "Alwin")).Thoughts);
    }

    private sealed class FakeLlmClient : ILlmClient
    {
        private readonly Func<IReadOnlyList<ChatMessage>, Task<LlmCompletionResult>> _handler;

        public FakeLlmClient(Func<IReadOnlyList<ChatMessage>, Task<LlmCompletionResult>> handler)
        {
            _handler = handler;
        }

        public int CallCount { get; private set; }

        public Task<LlmCompletionResult> CompleteChatAsync(
            IReadOnlyList<ChatMessage> messages,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return _handler(messages);
        }

        public Task<LlmCompletionResult> StreamChatAsync(
            IReadOnlyList<ChatMessage> messages,
            Action<string> onDelta,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public void Dispose() { }
    }
}
