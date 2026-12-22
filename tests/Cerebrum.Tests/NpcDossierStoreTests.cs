using Cerebrum.Core.Contracts;
using Cerebrum.Core.Memory;
using Xunit;

namespace Cerebrum.Tests;

public sealed class NpcDossierStoreTests : IDisposable
{
    private readonly string _tempDir;

    public NpcDossierStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_Dossier_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void LoadOrCreate_Save_And_RecordIntroduction_PersistReadableCyrillicJson()
    {
        var store = new NpcDossierStore(_tempDir);
        var profile = new NpcProfile(
            NpcId: "npc_dobroniega",
            DisplayName: "Добронега",
            RoleOrOccupation: "Трактирщица",
            Settlement: "Гостовия",
            Affection: 20,
            Mood: 65,
            PersonalityHint: "Гостеприимная",
            Age: 34,
            Gender: "Женский");

        var dossier = store.LoadOrCreate(profile);
        var path = store.ResolveDossierPath(profile.NpcId);

        Assert.True(File.Exists(path));
        Assert.Equal("Добронега", dossier.DisplayName);
        Assert.False(dossier.KnowsPlayerName);
        Assert.Null(dossier.KnownPlayerName);

        var updated = store.RecordIntroduction(profile.NpcId, "Расимир");
        Assert.True(updated.KnowsPlayerName);
        Assert.Equal("Расимир", updated.KnownPlayerName);

        updated.Thoughts = "Вежливый путник, заплатил за ужин.";
        store.Save(updated);

        var rawJson = File.ReadAllText(path);
        Assert.Contains("Добронега", rawJson);
        Assert.Contains("Расимир", rawJson);
        Assert.Contains("Вежливый путник, заплатил за ужин.", rawJson);
        Assert.DoesNotContain("\\u04", rawJson, StringComparison.OrdinalIgnoreCase);

        var reloaded = store.LoadOrCreate(profile);
        Assert.True(reloaded.KnowsPlayerName);
        Assert.Equal("Расимир", reloaded.KnownPlayerName);
        Assert.Equal("Вежливый путник, заплатил за ужин.", reloaded.Thoughts);

        var enriched = reloaded.EnrichProfile(profile);
        Assert.True(enriched.KnowsPlayerName);
        Assert.Equal("Расимир", enriched.KnownPlayerName);
        Assert.Equal("Вежливый путник, заплатил за ужин.", enriched.Thoughts);
    }

    [Fact]
    public void SyncFromMemoryStore_MirrorsSummaryMemoriesAndDialogueHistory()
    {
        using var memoryStore = new JsonMemoryStore();
        memoryStore.Initialize(_tempDir, "slot_1", "Racimir");

        const string npcId = "npc_alwin";
        memoryStore.AppendTurn(npcId, "Player", "Good day!", 1.0, "Gostovia");
        memoryStore.AppendTurn(npcId, "Npc", "Good day, stranger!", 1.0, "Gostovia");
        memoryStore.UpsertSummary(npcId, "Alwin greeted the player near the barn.", 2);
        memoryStore.AddMemoryFact(npcId, "barn_talk", "Talked about repairing the barn", 6, 1.0);

        var dossierStore = new NpcDossierStore(_tempDir);
        var profile = new NpcProfile(npcId, "Alwin", "Farmer", "Gostovia");

        var synced = dossierStore.SyncFromMemoryStore(profile, memoryStore, thoughts: "Seems helpful.");

        Assert.Equal("Alwin greeted the player near the barn.", synced.Summary);
        Assert.Equal("Seems helpful.", synced.Thoughts);
        Assert.Single(synced.Memories);
        Assert.Equal(2, synced.DialogueHistory.Count);
        Assert.Equal("Good day!", synced.DialogueHistory[0].MessageText);
    }

    [Fact]
    public void UpdateProfileMetadata_PreservesHistoryOver100TurnsAndSyncsThoughts()
    {
        using var memoryStore = new JsonMemoryStore();
        memoryStore.Initialize(_tempDir, "slot_1", "Racimir");

        const string npcId = "npc_alwin";
        for (var i = 1; i <= 125; i++)
        {
            memoryStore.AppendTurn(npcId, i % 2 == 1 ? "Player" : "Npc", $"Turn {i}", i, "Gostovia");
        }

        memoryStore.UpsertSummary(npcId, "Long friendship over many seasons.", 115);

        var dossierStore = new NpcDossierStore(_tempDir);
        var updatedProfile = new NpcProfile(npcId, "Alwin", "Master Farmer", "Gostovia", Affection: 80, Mood: 90);
        var dossier = dossierStore.UpdateProfileMetadata(updatedProfile);

        Assert.Equal(125, dossier.DialogueHistory.Count);
        Assert.Equal("Turn 125", dossier.DialogueHistory[^1].MessageText);
        Assert.Equal("Long friendship over many seasons.", dossier.Summary);
        Assert.Equal("Long friendship over many seasons.", dossier.Thoughts);
        Assert.Equal(80, dossier.Affection);
        Assert.Equal(90, dossier.Mood);
    }

    [Theory]
    [InlineData("Привет, меня зовут Расимир!", "Racimir", "Расимир")]
    [InlineData("Зови меня Олег.", "Racimir", "Олег")]
    [InlineData("Привет, я — Иван.", "Racimir", "Иван")]
    [InlineData("Hello, my name is Racimir.", "Racimir", "Racimir")]
    [InlineData("Hi, I'm Thomas.", "Racimir", "Thomas")]
    [InlineData("Привет, я путник из другой долины.", "Racimir", null)]
    [InlineData("Я ищу Racimir в этой деревне.", "Racimir", null)]
    [InlineData("I am looking for Racimir near the tavern.", "Racimir", null)]
    [InlineData("Меня зовут Racimir.", "Racimir", "Racimir")]
    [InlineData("I'm just looking around here.", "Racimir", null)]
    [InlineData("Как урожай в этом году?", "Racimir", null)]
    [InlineData("", "Racimir", null)]
    public void DetectPlayerSelfIntroduction_ExtractsRealNamesAndFiltersStopWords(
        string message,
        string defaultPlayerName,
        string? expected)
    {
        var detected = NpcDossierStore.DetectPlayerSelfIntroduction(message, defaultPlayerName);

        Assert.Equal(expected, detected);
    }

    [Fact]
    public void BuildReadableNpcId_IsDeterministicCollisionSafeAndPreservesEphemeral()
    {
        Assert.Equal("npc_unknown", NpcDossierStore.BuildReadableNpcId(null, "Bolebor"));
        Assert.Equal("npc_unknown", NpcDossierStore.BuildReadableNpcId("", "Bolebor"));
        Assert.Equal("npc_unknown", NpcDossierStore.BuildReadableNpcId("npc_unknown", "Bolebor"));

        string id1 = NpcDossierStore.BuildReadableNpcId("BP_NPC_C_1001", "Bolebor");
        string id1Again = NpcDossierStore.BuildReadableNpcId("BP_NPC_C_1001", "Bolebor");
        string id2 = NpcDossierStore.BuildReadableNpcId("BP_NPC_C_2002", "Bolebor");

        Assert.Equal(id1, id1Again);
        Assert.NotEqual(id1, id2);
        Assert.Matches(@"^Bolebor_[0-9a-f]{8}$", id1);
        Assert.Matches(@"^Bolebor_[0-9a-f]{8}$", id2);
    }

    [Fact]
    public void VirtualNpcCoins_SpendAndAdd_TracksBalanceSafely()
    {
        var store = new NpcDossierStore(_tempDir);
        var npc = new NpcProfile("Bolebor_12345678", "Bolebor", RoleOrOccupation: "Farmer");

        store.AddNpcCoins(npc, 20);
        string summaryBefore = store.GetPossessionsSummary(npc);
        Assert.Contains("Coins:", summaryBefore);

        // First spend within seeded+added coins succeeds; absurdly large spend fails without altering balance.
        Assert.False(store.TrySpendNpcCoins(npc, 50000, out int balanceBefore));
        Assert.True(balanceBefore >= 20);

        Assert.True(store.TrySpendNpcCoins(npc, 15, out int remaining));
        Assert.Equal(balanceBefore - 15, remaining);

        // Confirm balance persisted to disk.
        var reloaded = store.LoadOrCreate(npc);
        Assert.Equal(remaining, reloaded.Coins);
    }

    [Theory]
    [InlineData(0, 0, "Stranger")]
    [InlineData(14, 1, "Stranger")]
    [InlineData(15, 0, "Acquaintance")]
    [InlineData(10, 2, "Acquaintance")]
    [InlineData(45, 2, "Trusted Neighbor")]
    [InlineData(74, 5, "Trusted Neighbor")]
    [InlineData(75, 5, "Trusted Neighbor")]
    [InlineData(75, 6, "Close Friend")]
    [InlineData(100, 20, "Close Friend")]
    public void ComputeRelationshipTier_ReturnsExpectedTier(int affection, int turnCount, string expectedTier)
    {
        Assert.Equal(expectedTier, NpcDossierStore.ComputeRelationshipTier(affection, turnCount));
    }

    [Fact]
    public void FormatDossierFileName_And_LegacyMigration_WorkCleanly()
    {
        Assert.Equal("Rajner (a8e0aeff).json", NpcDossierStore.FormatDossierFileName("Rajner_a8e0aeff"));
        Assert.Equal("npc_alwin.json", NpcDossierStore.FormatDossierFileName("npc_alwin"));

        var store = new NpcDossierStore(_tempDir);
        string npcsDir = Path.Combine(_tempDir, NpcDossierStore.NpcsDirectoryName);
        Directory.CreateDirectory(npcsDir);

        string legacyPath = Path.Combine(npcsDir, "Rajner_a8e0aeff.json");
        string newPath = Path.Combine(npcsDir, "Rajner (a8e0aeff).json");
        File.WriteAllText(legacyPath, """{"NpcId":"Rajner_a8e0aeff","DisplayName":"Rajner","KnowsPlayerName":true,"KnownPlayerName":"Oleg"}""");

        var profile = new NpcProfile("Rajner_a8e0aeff", "Rajner");
        NpcDossier loaded = store.LoadOrCreate(profile);
        Assert.True(loaded.KnowsPlayerName);
        Assert.Equal("Oleg", loaded.KnownPlayerName);

        store.Save(loaded);
        Assert.True(File.Exists(newPath));
        Assert.False(File.Exists(legacyPath));
    }

    [Fact]
    public void CleanupStaleTempFiles_DeletesOnlyTmpFiles()
    {
        string tmpRoot = Path.Combine(_tempDir, "campaign_index.json.tmp");
        string nestedDir = Path.Combine(_tempDir, "saves", "save_alpha");
        Directory.CreateDirectory(nestedDir);
        string tmpNested = Path.Combine(nestedDir, "campaign.json.1234.tmp");
        string keepJson = Path.Combine(nestedDir, "campaign.json");

        File.WriteAllText(tmpRoot, "{}");
        File.WriteAllText(tmpNested, "{}");
        File.WriteAllText(keepJson, "{}");

        int removed = JsonFileStorage.CleanupStaleTempFiles(_tempDir);
        Assert.Equal(2, removed);
        Assert.False(File.Exists(tmpRoot));
        Assert.False(File.Exists(tmpNested));
        Assert.True(File.Exists(keepJson));
    }
}
