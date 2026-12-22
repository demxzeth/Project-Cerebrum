using Cerebrum.Core.Contracts;
using Cerebrum.Core.Gameplay;
using Cerebrum.Core.Memory;
using Xunit;

namespace Cerebrum.Tests;

public sealed class VillageTaskServiceTests
{
    [Fact]
    public void CreateAndCompleteTask_UpdatesGiverRecipientVillageRumor_WithoutGoldOrAffection()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "CerebrumTests_VTask_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            var ledger = new CampaignLedger(Path.Combine(tempDir, "ledger.json"));
            var dossiers = new NpcDossierStore(tempDir);
            using var memory = new JsonMemoryStore();
            memory.Initialize(tempDir, "test_campaign");
            var rumors = new RumorService(memory);

            var giverProfile = new NpcProfile("npc_giver", "Rajner", "Villager", "Oakhaven", Affection: 15, Mood: 50);
            var recipientProfile = new NpcProfile("npc_worker", "Dobromir", "Woodcutter", "Oakhaven", Affection: 10, Mood: 50);
            var bystanderProfile = new NpcProfile("npc_bystander", "Adelina", "Farmer", "Oakhaven", Affection: 5, Mood: 50);

            var giver = dossiers.LoadOrCreate(giverProfile);
            giver.Settlement = "Oakhaven";
            giver.Mood = 50;
            dossiers.Save(giver);

            var recipient = dossiers.LoadOrCreate(recipientProfile);
            recipient.Settlement = "Oakhaven";
            recipient.Mood = 50;
            dossiers.Save(recipient);

            var bystander = dossiers.LoadOrCreate(bystanderProfile);
            bystander.Settlement = "Oakhaven";
            bystander.Mood = 50;
            dossiers.Save(bystander);

            var service = new VillageTaskService(ledger, dossiers, rumors);

            bool created = service.TryCreateTaskFromVillageDeficit(
                giverNpcId: "npc_giver",
                giverName: "Rajner",
                recipientNpcId: "npc_worker",
                recipientName: "Dobromir",
                recipientRole: "Woodcutter",
                missingSummary: "Low firewood stock",
                currentInGameDay: 5,
                out VillageTaskRecord? task);

            Assert.True(created);
            Assert.NotNull(task);
            Assert.Equal("Firewood", task!.ResourceName);
            Assert.False(task.Completed);

            bool completed = service.CompleteTaskAndSpreadRumor(
                task.TaskId,
                settlement: "Oakhaven",
                currentInGameDay: 6,
                out VillageTaskRecord? completedTask,
                out VillageRumor? spreadRumor,
                isRussian: false);

            Assert.True(completed);
            Assert.NotNull(completedTask);
            Assert.True(completedTask!.Completed);
            Assert.NotNull(spreadRumor);
            Assert.Equal(spreadRumor!.Id, completedTask.RumorId);

            // Giver: +8 direct +2 rumor = +10 PlayerRelation, +5 direct +2 rumor = +7 Mood, Affection untouched
            var giverAfter = System.Text.Json.JsonSerializer.Deserialize<NpcDossier>(
                File.ReadAllText(dossiers.ResolveDossierPath("npc_giver")))!;
            Assert.Equal(VillageTaskService.GiverRelationBonus + VillageTaskService.RumorRelationBonus, giverAfter.PlayerRelation);
            Assert.Equal(50 + VillageTaskService.GiverMoodBonus + VillageTaskService.RumorMoodBonus, giverAfter.Mood);
            Assert.Equal(15, giverAfter.Affection);

            // Recipient: +10 direct +2 rumor = +12 PlayerRelation, +7 direct +2 rumor = +9 Mood, Affection untouched
            var recipientAfter = System.Text.Json.JsonSerializer.Deserialize<NpcDossier>(
                File.ReadAllText(dossiers.ResolveDossierPath("npc_worker")))!;
            Assert.Equal(VillageTaskService.RecipientRelationBonus + VillageTaskService.RumorRelationBonus, recipientAfter.PlayerRelation);
            Assert.Equal(50 + VillageTaskService.RecipientMoodBonus + VillageTaskService.RumorMoodBonus, recipientAfter.Mood);
            Assert.Equal(10, recipientAfter.Affection);

            // Bystander: +2 rumor only
            var bystanderAfter = System.Text.Json.JsonSerializer.Deserialize<NpcDossier>(
                File.ReadAllText(dossiers.ResolveDossierPath("npc_bystander")))!;
            Assert.Equal(VillageTaskService.RumorRelationBonus, bystanderAfter.PlayerRelation);
            Assert.Equal(50 + VillageTaskService.RumorMoodBonus, bystanderAfter.Mood);
            Assert.Equal(5, bystanderAfter.Affection);

            // Completing twice must fail cleanly.
            Assert.False(service.CompleteTaskAndSpreadRumor(task.TaskId, "Oakhaven", 6, out _, out _));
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
