using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Coop;
using Cerebrum.Core.Memory;
using Cerebrum.Core.Prompts;
using Xunit;

namespace Cerebrum.Tests;

public sealed class CoopAttributionTests : IDisposable
{
    private readonly string _tempDir;

    public CoopAttributionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_Coop_" + Guid.NewGuid().ToString("N"));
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
    public void PlayerIdentity_StableGuidAndNamePrecedence()
    {
        var first = new PlayerIdentityStore(_tempDir);
        string guid = first.Guid;
        Assert.True(Guid.TryParse(guid, out _));

        // Same installation keeps the GUID across store instances.
        var second = new PlayerIdentityStore(_tempDir);
        Assert.Equal(guid, second.Guid);

        // Override wins over in-game name; raw UE actor names are rejected.
        Assert.Equal("Override", second.Resolve("Override", "Racimir").DisplayName);
        Assert.Equal("Racimir", second.Resolve(null, "Racimir").DisplayName);
        Assert.Equal("Player", second.Resolve(null, "BP_PlayerCharacter_C_42").DisplayName);
        Assert.Equal("Player", second.Resolve("  ", null).DisplayName);
    }

    [Fact]
    public void MemoryStore_PersistsPlayerAttributionOnTurnsAndFacts()
    {
        string saveDir = Path.Combine(_tempDir, "slot_attr");
        using var store = new JsonMemoryStore();
        store.Initialize(saveDir, "campaign_attr", "Racimir");

        store.AppendTurn("npc_1", "Player", "Hello, I am Bran.", 1.0, "Gostovia", "guid-bran", "Bran");
        store.AppendTurn("npc_1", "Npc", "Well met, Bran.", 1.0, "Gostovia");
        store.AddMemoryFact("npc_1", "bran_home", "Bran lives near the lake.", 5, 1.0, "guid-bran", "Bran");

        var turns = store.GetRecentTurns("npc_1", 10);
        Assert.Equal(2, turns.Count);
        Assert.Equal("guid-bran", turns[0].SpeakerPlayerGuid);
        Assert.Equal("Bran", turns[0].SpeakerPlayerName);
        Assert.Null(turns[1].SpeakerPlayerGuid);

        var facts = store.GetMemories("npc_1", 10);
        Assert.Single(facts);
        Assert.Equal("guid-bran", facts[0].PlayerGuid);
        Assert.Equal("Bran", facts[0].PlayerName);
    }

    [Fact]
    public void DossierStore_RecordKnownPlayerUpsertsAndKeepsLegacySlot()
    {
        string saveDir = Path.Combine(_tempDir, "slot_dossier");
        var store = new NpcDossierStore(saveDir);

        var profile = new NpcProfile("npc_1", "Alwin", "Farmer", "Gostovia");
        store.LoadOrCreate(profile);

        NpcDossier afterFirst = store.RecordKnownPlayer("npc_1", "guid-a", "Racimir", knowsName: true);
        Assert.Single(afterFirst.KnownPlayers);
        Assert.True(afterFirst.KnowsPlayerName);
        Assert.Equal("Racimir", afterFirst.KnownPlayerName);

        // Second player gets own entry; legacy slot stays with the first introducer.
        NpcDossier afterSecond = store.RecordKnownPlayer("npc_1", "guid-b", "Bran", knowsName: false);
        Assert.Equal(2, afterSecond.KnownPlayers.Count);
        Assert.Equal("Racimir", afterSecond.KnownPlayerName);
        Assert.False(afterSecond.KnownPlayers.Single(k => k.Guid == "guid-b").KnowsName);

        // Repeat sighting updates the same entry instead of duplicating.
        NpcDossier afterThird = store.RecordKnownPlayer("npc_1", "guid-b", "Bronislaw", knowsName: true);
        Assert.Equal(2, afterThird.KnownPlayers.Count);
        var bran = afterThird.KnownPlayers.Single(k => k.Guid == "guid-b");
        Assert.Equal("Bronislaw", bran.DisplayName);
        Assert.True(bran.KnowsName);

        // Enrichment exposes per-player knowledge to the profile.
        NpcDossier dossier = store.LoadOrCreate(profile);
        NpcProfile enriched = dossier.EnrichProfile(profile);
        Assert.Equal(2, enriched.KnownPlayers!.Count);
    }

    [Fact]
    public void PromptBuilder_AttributesTurnsFactsAndListsKnownVisitors()
    {
        var config = new CerebrumConfig { EnablePromptCaching = false, Language = "en" };
        var builder = new DialoguePromptBuilder(config);

        var npc = new NpcProfile(
            NpcId: "npc_alwin",
            DisplayName: "Alwin",
            RoleOrOccupation: "Farmer",
            Settlement: "Gostovia",
            Affection: 35,
            Mood: 70,
            KnownPlayers: new[]
            {
                new KnownPlayerProfile("guid-a", "Racimir", KnowsName: true),
                new KnownPlayerProfile("guid-b", "Bran", KnowsName: false)
            },
            CurrentPlayerGuid: "guid-b",
            CurrentPlayerDisplayName: "Bran");

        var world = new WorldContext("slot_1", "Spring", 1, 1, PlayerName: "Bran");
        var turns = new[]
        {
            new DialogueTurnRecord(1, "npc_alwin", "Player", "I am Racimir.", 1.0, "Gostovia", DateTimeOffset.UtcNow, "guid-a", "Racimir"),
            new DialogueTurnRecord(2, "npc_alwin", "Npc", "Well met, Racimir.", 1.0, "Gostovia", DateTimeOffset.UtcNow),
            new DialogueTurnRecord(3, "npc_alwin", "Player", "And I am Bran.", 1.0, "Gostovia", DateTimeOffset.UtcNow, "guid-b", "Bran")
        };
        var memories = new[]
        {
            new NpcMemoryFact(1, "npc_alwin", "m1", "bran_home", "Bran lives near the lake.", 5, 1.0, null, "guid-b", "Bran")
        };

        PromptPayload payload = builder.Build(npc, world, null, memories, turns, "Where is the lake?");

        string system = string.Join("\n", payload.Messages.Where(m => m.Role == ChatRole.System).Select(m => m.Content));
        Assert.Contains("Racimir", system);
        Assert.Contains("Bran", system);
        Assert.Contains("current speaker", system);
        Assert.Contains("[Bran]", system);
        Assert.Contains("Bran lives near the lake.", system);

        var userMessages = payload.Messages.Where(m => m.Role == ChatRole.User).Select(m => m.Content).ToList();
        Assert.Contains("[Racimir] I am Racimir.", userMessages);
        Assert.Contains("[Bran] And I am Bran.", userMessages);
        Assert.Contains("Where is the lake?", userMessages);
    }

    [Fact]
    public void Config_CoopFieldsNormalizeAndRoundTripThroughSnapshot()
    {
        var config = new CerebrumConfig
        {
            CoopEnabled = true,
            CoopRole = "guest",
            CoopLlmSource = "OWN",
            CoopHostPort = 999999,
            CoopHostAddress = "  192.168.1.50  "
        };
        config.ValidateAndNormalize();

        Assert.Equal("Guest", config.CoopRole);
        Assert.Equal("Own", config.CoopLlmSource);
        Assert.Equal(65535, config.CoopHostPort);
        Assert.Equal("192.168.1.50", config.CoopHostAddress);

        CerebrumConfig snapshot = config.CreateSnapshot();
        Assert.Equal("Guest", snapshot.CoopRole);
        Assert.Equal("Own", snapshot.CoopLlmSource);
        Assert.Equal(65535, snapshot.CoopHostPort);
        Assert.True(snapshot.CoopEnabled);
    }
}
