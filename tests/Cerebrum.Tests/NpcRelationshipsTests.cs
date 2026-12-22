using Cerebrum.Core.Contracts;
using Cerebrum.Core.Memory;
using Xunit;

namespace Cerebrum.Tests;

public sealed class NpcRelationshipsTests
{
    private static NpcProfile MakeProfile(string id, string name, string settlement = "Oakhaven", int affection = 10, int mood = 20) =>
        new(id, name, "Farmer", settlement, Affection: affection, Mood: mood);

    [Fact]
    public void AdjustPlayerRelation_IsIndependentFromAffectionAndMood_AndClamps()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_Rel_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new NpcDossierStore(tempDir);
            var profile = MakeProfile("npc_rajner", "Rajner", affection: 10, mood: 20);
            _ = store.LoadOrCreate(profile);

            store.AdjustPlayerRelation("npc_rajner", 25, "helped_village");

            var dossier = store.LoadOrCreate(profile);
            var enriched = dossier.EnrichProfile(profile);

            Assert.Equal(25, enriched.PlayerRelation);
            Assert.Equal(10, enriched.Affection);
            Assert.Equal(20, enriched.Mood);

            store.AdjustPlayerRelation("npc_rajner", 500, "heroic");
            Assert.Equal(100, store.LoadOrCreate(profile).PlayerRelation);

            store.AdjustPlayerRelation("npc_rajner", -500, "betrayal");
            Assert.Equal(-100, store.LoadOrCreate(profile).PlayerRelation);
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
    public void AdjustNpcRelationship_ComputesStatusTagsAndPersists()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_Graph_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new NpcDossierStore(tempDir);
            var profileA = MakeProfile("npc_a", "Alwin");
            _ = store.LoadOrCreate(profileA);

            store.AdjustNpcRelationship("npc_a", "npc_b", "Dobromir", 30, "shared_meal", inGameDay: 4);
            store.AdjustNpcRelationship("npc_a", "npc_c", "Bolebor", -30, "argument", inGameDay: 5);

            var dossier = store.LoadOrCreate(profileA);
            Assert.Equal(2, dossier.NpcRelationships.Count);

            var friend = dossier.NpcRelationships.Single(r => r.TargetNpcId == "npc_b");
            Assert.Equal(30, friend.Score);
            Assert.Equal("friend", friend.StatusTag);

            var rival = dossier.NpcRelationships.Single(r => r.TargetNpcId == "npc_c");
            Assert.Equal(-30, rival.Score);
            Assert.True(rival.StatusTag is "rival" or "grudge");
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
    public void ApplyVillageRumorMoodAndRelationBuff_IsIdempotentPerRumorId()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_Buff_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new NpcDossierStore(tempDir);
            var profile = MakeProfile("npc_1", "Adelina", settlement: "Oakhaven", affection: 0, mood: 50);
            var a = store.LoadOrCreate(profile);
            a.Settlement = "Oakhaven";
            a.Mood = 50;
            store.Save(a);

            store.ApplyVillageRumorMoodAndRelationBuff("Oakhaven", rumorId: 42, relationDelta: 2, moodDelta: 3);
            store.ApplyVillageRumorMoodAndRelationBuff("Oakhaven", rumorId: 42, relationDelta: 2, moodDelta: 3);

            var reloaded = System.Text.Json.JsonSerializer.Deserialize<NpcDossier>(
                File.ReadAllText(store.ResolveDossierPath("npc_1")))!;
            Assert.Equal(2, reloaded.PlayerRelation);
            Assert.Equal(53, reloaded.Mood);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
