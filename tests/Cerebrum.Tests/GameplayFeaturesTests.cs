using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Gameplay;
using Cerebrum.Core.Localization;
using Cerebrum.Core.Memory;
using Cerebrum.Core.Prompts;
using Cerebrum.Core.Tools;
using Xunit;

namespace Cerebrum.Tests;

public sealed class GameplayFeaturesTests
{
    [Fact]
    public void CampaignLedger_PersistsAtomicallyAndEnforcesDailyAllowanceAndCarryCap()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cerebrum_ledger_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var ledger = new CampaignLedger(tempDir);

            // Regular villager daily cap: 25 coins, 2 items.
            Assert.True(ledger.TryConsumeDailyAllowance("npc_alwin", "Villager", dayInt: 3, coinsDelta: 20, itemsDelta: 1));
            Assert.False(ledger.TryConsumeDailyAllowance("npc_alwin", "Villager", dayInt: 3, coinsDelta: 10, itemsDelta: 0));
            // Resets on next day.
            Assert.True(ledger.TryConsumeDailyAllowance("npc_alwin", "Villager", dayInt: 4, coinsDelta: 25, itemsDelta: 2));

            // Merchant daily cap: 120 coins, 4 items.
            Assert.True(ledger.TryConsumeDailyAllowance("npc_vendor", "Merchant", dayInt: 3, coinsDelta: 100, itemsDelta: 3));
            Assert.False(ledger.TryConsumeDailyAllowance("npc_vendor", "Merchant", dayInt: 3, coinsDelta: 30, itemsDelta: 0));

            // Carry cap: 45kg max.
            Assert.True(ledger.AddCarriedItem("npc_alwin", "Log", "Log", count: 10, unitWeightKg: 4.0f, out float kg1));
            Assert.Equal(40.0f, kg1);
            Assert.False(ledger.AddCarriedItem("npc_alwin", "Log", "Log", count: 2, unitWeightKg: 4.0f, out _));

            // Reload from disk verifies ledger.json atomic persistence.
            var reloaded = new CampaignLedger(tempDir);
            (int count, float totalKg) = reloaded.GetCarriedSummary("npc_alwin");
            Assert.Equal(10, count);
            Assert.Equal(40.0f, totalKg);

            IReadOnlyList<CarriedItemStack> returned = reloaded.TakeAllCarriedItems("npc_alwin");
            Assert.Single(returned);
            Assert.Equal((0, 0f), reloaded.GetCarriedSummary("npc_alwin"));

            // Bargain modifier expiry.
            reloaded.SetBargain("npc_vendor", 0.85f, 1.10f, expiresDay: 5.0);
            Assert.NotNull(reloaded.GetActiveBargain("npc_vendor", currentDay: 4.5));
            Assert.Null(reloaded.GetActiveBargain("npc_vendor", currentDay: 6.0));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FavorAndLoanServices_CompleteLifecycleAndBlockOverdueDebts()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cerebrum_loan_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var ledger = new CampaignLedger(tempDir);
            using var memory = new JsonMemoryStore();
            memory.Initialize(tempDir, "slot1", "Racimir");

            var favorSvc = new FavorQuestService(ledger);
            FavorQuestRecord favor = favorSvc.CreateFavor("npc_bob", "Bob", "Flax", "Flax", count: 5, rewardCoins: 60, durationDays: 2, currentDay: 1.0);
            Assert.Equal("Flax", favor.ItemRowName);
            Assert.NotNull(ledger.GetActiveFavorForNpc("npc_bob"));

            FavorQuestRecord? completed = favorSvc.TryCompleteFavor("npc_bob");
            Assert.NotNull(completed);
            Assert.True(completed.Completed);
            Assert.Null(ledger.GetActiveFavorForNpc("npc_bob"));

            var loanSvc = new LoanService(ledger);
            Assert.True(loanSvc.TryIssueLoan("npc_creditor", "Dobroniega", principal: 100, interestPercent: 20, currentDay: 1.0, out LoanRecord? loan, out _));
            Assert.NotNull(loan);
            Assert.Equal(120, loan.AmountDue);

            int overdueCount = loanSvc.ProcessOverdueLoans(currentDay: 10.0, memory, settlement: "Gostovia", language: "ru");
            Assert.Equal(1, overdueCount);
            Assert.True(loanSvc.TryIssueLoan("npc_other", "Edwin", principal: 50, interestPercent: 15, currentDay: 10.0, out LoanRecord? secondLoan, out _));
            Assert.NotNull(secondLoan);
            Assert.NotEmpty(memory.GetActiveRumors("Gostovia", 10.0));

            LoanRecord? repaid = ledger.RepayLoan("npc_creditor");
            Assert.NotNull(repaid);
            Assert.True(repaid.Repaid);
            LoanRecord? repaidSecond = ledger.RepayLoan("npc_other");
            Assert.NotNull(repaidSecond);
            Assert.False(ledger.HasAnyOverdueLoan());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void VillageIncidentAndHeirUpbringing_WorkWithExpectedCluesAndCooldowns()
    {
        var ledger = new CampaignLedger();
        var director = new VillageIncidentDirector(ledger);

        var residents = new List<(string, string)>
        {
            ("npc_1", "Alwin"),
            ("npc_2", "Sambor"),
            ("npc_3", "Uniegost"),
            ("npc_4", "Dobroniega")
        };

        VillageIncidentRecord? incident = director.TryGenerateSeasonalIncident(1, "Spring", residents, language: "en", new Random(42));
        Assert.NotNull(incident);
        Assert.False(incident.Resolved);
        Assert.NotEmpty(incident.WitnessClues);

        VillageIncidentRecord? resolved = ledger.ResolveIncident(incident.IncidentId);
        Assert.NotNull(resolved);
        Assert.True(resolved.Resolved);

        var heirSvc = new HeirUpbringingService(ledger);
        Assert.True(heirSvc.TryMentor("hunting", "brave", currentDay: 5.0, out HeirUpbringingRecord rec1));
        Assert.Equal(25f, rec1.SkillPoints["Hunting"]);
        Assert.Contains("brave", rec1.Traits);

        // Same day cooldown blocks second lesson.
        Assert.False(heirSvc.TryMentor("farming", "patient", currentDay: 5.5, out _));
        // Next day succeeds.
        Assert.True(heirSvc.TryMentor("farming", "patient", currentDay: 6.1, out HeirUpbringingRecord rec2));
        Assert.Equal(25f, rec2.SkillPoints["Farming"]);
    }

    [Fact]
    public void ToolCallParser_ParsesAndSetsConfirmationOnAllGameplayTools()
    {
        string rawReply =
            "Возьми эти монеты и идём в лес.\n" +
            "{\"action\": \"give_coins\", \"args\": {\"amount\": 30}}\n" +
            "{\"action\": \"request_coins\", \"args\": {\"amount\": 250}}\n" +
            "{\"action\": \"give_item\", \"args\": {\"item\": \"Torch\", \"count\": 2}}\n" +
            "{\"action\": \"take_item\", \"args\": {\"item\": \"Log\", \"count\": 5}}\n" +
            "{\"action\": \"carry_items_for_player\", \"args\": {\"item\": \"Stone\", \"count\": 10}}\n" +
            "{\"action\": \"follow_player\", \"args\": {\"mode\": \"hunt\"}}\n" +
            "{\"action\": \"lead_player_to_target\", \"args\": {\"target\": \"Smithy\"}}\n" +
            "{\"action\": \"play_emote\", \"args\": {\"emote\": \"laugh\"}}\n" +
            "{\"action\": \"create_favor_quest\", \"args\": {\"item\": \"Flax\", \"count\": 10, \"reward_coins\": 80, \"days\": 2}}\n" +
            "{\"action\": \"take_loan\", \"args\": {\"amount\": 150, \"interest_percent\": 20}}\n" +
            "{\"action\": \"assign_workplace\", \"args\": {\"building\": \"Woodshed\"}}\n" +
            "{\"action\": \"resolve_incident\", \"args\": {\"verdict\": \"fine\"}}\n" +
            "{\"action\": \"conditional_recruit\", \"args\": {}}\n" +
            "{\"action\": \"mentor_heir\", \"args\": {\"skill\": \"hunting\", \"trait\": \"bold\"}}";

        ParsedAssistantReply parsed = ToolCallParser.Parse(rawReply);

        Assert.Equal("Возьми эти монеты и идём в лес.", parsed.VisibleText);
        Assert.Equal(14, parsed.ToolCalls.Count);
        Assert.All(parsed.ToolCalls, tc => Assert.False(tc.RequiresConfirmation));
    }

    [Fact]
    public void DialoguePromptBuilder_IncludesGameplayBlocksAndExtractsAsideRemark()
    {
        var cfg = new CerebrumConfig { Language = "en", EnableToolCalling = true };
        var builder = new DialoguePromptBuilder(cfg);

        var npc = new NpcProfile("npc_alwin", "Alwin", "Hunter", "Gostovia", 40, 60, IsPlayerVillager: true);
        var world = new WorldContext("slot1", "Summer", 2, 3, "Racimir", "14:00 (Afternoon)", "Clear");
        var ctx = new ActiveGameplayContext(
            Player: new PlayerSensoryContext(0.85f, 0.9f, 0.7f, 0.8f, 0.1f, 22f, 340, 18.5f, 35f, IsInCombat: false, IsMounted: false,
                [new InventoryItemSummary("BroadleafPlantain", "Plantain", 4, 0.1f)],
                EquippedItems: ["Wooden Axe", "Linen Shirt"]),
            Village: new VillageConditionContext("MyVillage", 8, 1250, 0, true, ["Smithy needs repairs (42%)"]),
            NearbyListener: new NearbyListenerContext("npc_dagobert", "Dagobert", "Farmer", 1234),
            ActiveFavorSummary: "Bring Flax x5 by day 6",
            CarriedItemsCount: 3,
            CarriedWeightKg: 6.0f,
            NpcPossessionsSummary: "Coins: 18 | Items: Apple x2, Stick x3");

        PromptPayload payload = builder.Build(npc, world, null, null, null, "Hello!", configOverride: cfg, gameplayContext: ctx);
        string combinedSystem = string.Join("\n", payload.Messages.Where(m => m.Role == ChatRole.System).Select(m => m.Content));

        Assert.Contains("[Player Appearance & Carry Load]", combinedSystem);
        Assert.Contains("Coins: 340", combinedSystem);
        Assert.Contains("Weight: 18.5/35kg", combinedSystem);
        Assert.Contains("Equipped: <data>Wooden Axe, Linen Shirt</data>", combinedSystem);
        Assert.DoesNotContain("Plantain", combinedSystem);
        Assert.Contains("NPC Possessions (items you actually own): <data>Coins: 18 | Items: Apple x2, Stick x3</data>", combinedSystem);
        Assert.Contains("[Village Conditions]", combinedSystem);
        Assert.Contains("DynastyRep: 1250", combinedSystem);
        Assert.Contains("[Nearby Listener]", combinedSystem);
        Assert.Contains("Dagobert", combinedSystem);

        string rawWithAside = "Good day, Racimir.\n[ASIDE: Dagobert] Watch out for wolves near the bridge!";
        string cleaned = DialoguePromptBuilder.ExtractAsideRemark(rawWithAside, out string? speaker, out string? aside);
        Assert.Equal("Good day, Racimir.", cleaned);
        Assert.Equal("Dagobert", speaker);
        Assert.Equal("Watch out for wolves near the bridge!", aside);
    }

    [Fact]
    public void ConfigSnapshotAndStrings_IncludeAllFeatureTogglesAndLocalizedKeys()
    {
        var original = new CerebrumConfig
        {
            EnableInventoryAndCoinActions = false,
            EnableCompanionAndMovementActions = false,
            EnableDynamicQuestsAndLoans = true,
            EnableSocialAndProactiveEvents = false
        };

        CerebrumConfig snap = original.CreateSnapshot();
        Assert.False(snap.EnableInventoryAndCoinActions);
        Assert.False(snap.EnableCompanionAndMovementActions);
        Assert.True(snap.EnableDynamicQuestsAndLoans);
        Assert.False(snap.EnableSocialAndProactiveEvents);

        string[] requiredKeys =
        [
            "McmEnableInventoryAndCoinActions",
            "McmEnableCompanionAndMovementActions",
            "McmEnableDynamicQuestsAndLoans",
            "McmEnableSocialAndProactiveEvents",
            "ToolCoinsGiven",
            "ToolFavorCreated",
            "ToolLoanIssued",
            "ToolIncidentResolved",
            "ToolHeirMentored"
        ];

        foreach (string key in requiredKeys)
        {
            string ru = CerebrumStrings.Get("ru", key, "a", "b", "c", "d");
            string en = CerebrumStrings.Get("en", key, "a", "b", "c", "d");
            Assert.NotEqual(key, ru);
            Assert.NotEqual(key, en);
        }
    }

    [Fact]
    public void NpcDossierStore_VirtualInventory_SeedsConsumesAndAddsCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "CerebrumTests", $"NpcInv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var store = new NpcDossierStore(tempDir);
            var npc = new NpcProfile("npc_dobroniega", "Dobroniega", "Merchant", "Gostovia", 50, 50, Age: 34);

            string summary = store.GetPossessionsSummary(npc);
            Assert.Contains("Coins:", summary);
            Assert.Contains("Apple x", summary);

            Assert.True(store.TryConsumeNpcItem(npc, "Apple", 1, out string matchedRow));
            Assert.Equal("Apple", matchedRow);
            Assert.False(store.TryConsumeNpcItem(npc, "DiamondSword", 1, out _));

            store.AddNpcItem(npc, "Stick", "Stick", 3);
            Assert.Contains("Stick x3", store.GetPossessionsSummary(npc));

            store.UpdateAffectionAndMood(npc, affection: 62, mood: 75);
            NpcDossier loaded = System.Text.Json.JsonSerializer.Deserialize<NpcDossier>(
                File.ReadAllText(store.ResolveDossierPath(npc.NpcId)),
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            Assert.Equal(62, loaded.Affection);
            Assert.Equal(75, loaded.Mood);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
