using Cerebrum.Core.Contracts;
using Cerebrum.Core.Memory;

namespace Cerebrum.Core.Gameplay;

/// <summary>
/// Manages dynamic, non-gold village aid tasks generated from real settlement deficits.
/// Completing a task improves PlayerRelation and Mood for giver, recipient, and villagers via a local rumor.
/// </summary>
public sealed class VillageTaskService
{
    public const int GiverRelationBonus = 8;
    public const int GiverMoodBonus = 5;
    public const int RecipientRelationBonus = 10;
    public const int RecipientMoodBonus = 7;
    public const int RumorRelationBonus = 2;
    public const int RumorMoodBonus = 2;
    public const int DefaultRumorImportance = 6;
    public const int DefaultRumorDecayDays = 7;

    private readonly CampaignLedger _ledger;
    private readonly NpcDossierStore _dossierStore;
    private readonly RumorService? _rumorService;

    public VillageTaskService(
        CampaignLedger ledger,
        NpcDossierStore dossierStore,
        RumorService? rumorService = null)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _dossierStore = dossierStore ?? throw new ArgumentNullException(nameof(dossierStore));
        _rumorService = rumorService;
    }

    public bool TryCreateTaskFromVillageDeficit(
        string giverNpcId,
        string giverName,
        string recipientNpcId,
        string recipientName,
        string recipientRole,
        string? missingSummary,
        double currentInGameDay,
        out VillageTaskRecord? createdTask,
        int durationDays = 3,
        string? overrideResourceName = null,
        int overrideRequiredCount = 0)
    {
        createdTask = null;
        if (string.IsNullOrWhiteSpace(giverNpcId) || string.IsNullOrWhiteSpace(recipientNpcId))
        {
            return false;
        }

        string? resourceName = !string.IsNullOrWhiteSpace(overrideResourceName)
            ? overrideResourceName.Trim()
            : InferResourceFromDeficit(missingSummary);

        if (string.IsNullOrWhiteSpace(resourceName))
        {
            return false;
        }

        int requiredCount = overrideRequiredCount > 0
            ? Math.Clamp(overrideRequiredCount, 1, 50)
            : InferDefaultCountForResource(resourceName);

        int safeDuration = Math.Clamp(durationDays, 1, 14);
        var task = new VillageTaskRecord(
            TaskId: $"vtask_{Guid.NewGuid():N}",
            GiverNpcId: giverNpcId.Trim(),
            GiverName: string.IsNullOrWhiteSpace(giverName) ? giverNpcId.Trim() : giverName.Trim(),
            RecipientNpcId: recipientNpcId.Trim(),
            RecipientName: string.IsNullOrWhiteSpace(recipientName) ? recipientNpcId.Trim() : recipientName.Trim(),
            RecipientRole: string.IsNullOrWhiteSpace(recipientRole) ? "Villager" : recipientRole.Trim(),
            ResourceName: resourceName,
            RequiredCount: requiredCount,
            CreatedDay: currentInGameDay,
            DeadlineDay: currentInGameDay + safeDuration,
            Completed: false,
            RumorId: 0);

        if (!_ledger.TryAddVillageTask(task))
        {
            return false;
        }

        createdTask = task;
        return true;
    }

    public bool CompleteTaskAndSpreadRumor(
        string taskId,
        string? settlement,
        double currentInGameDay,
        out VillageTaskRecord? completedTask,
        out VillageRumor? spreadRumor,
        bool isRussian = true)
    {
        completedTask = null;
        spreadRumor = null;

        if (string.IsNullOrWhiteSpace(taskId))
        {
            return false;
        }

        VillageTaskRecord? existing = _ledger.GetVillageTaskById(taskId);
        if (existing is null || existing.Completed)
        {
            return false;
        }

        string rumorText = isRussian
            ? $"Староста помог деревне: доставил {existing.ResourceName} x{existing.RequiredCount} для {existing.RecipientName} ({existing.RecipientRole}) по просьбе {existing.GiverName}."
            : $"The leader helped the village by delivering {existing.ResourceName} x{existing.RequiredCount} to {existing.RecipientName} ({existing.RecipientRole}) at {existing.GiverName}'s request.";

        string effectiveSettlement = string.IsNullOrWhiteSpace(settlement) ? "Valley" : settlement.Trim();

        if (_rumorService is not null)
        {
            spreadRumor = _rumorService.RecordRumor(
                effectiveSettlement,
                existing.GiverNpcId,
                rumorText,
                importance: DefaultRumorImportance,
                currentInGameDay: currentInGameDay,
                decayDays: DefaultRumorDecayDays,
                isGlobal: false);
        }

        long rumorId = spreadRumor?.Id ?? 0;
        if (!_ledger.MarkVillageTaskCompleted(existing.TaskId, rumorId, out completedTask))
        {
            return false;
        }

        // Direct bonuses: giver and recipient (PlayerRelation & Mood only — Affection and gold untouched).
        _dossierStore.AdjustPlayerRelation(existing.GiverNpcId, GiverRelationBonus, "village_task_completed");
        _dossierStore.AdjustMood(existing.GiverNpcId, GiverMoodBonus);

        if (!string.Equals(existing.GiverNpcId, existing.RecipientNpcId, StringComparison.OrdinalIgnoreCase))
        {
            _dossierStore.AdjustPlayerRelation(existing.RecipientNpcId, RecipientRelationBonus, "village_task_delivered");
            _dossierStore.AdjustMood(existing.RecipientNpcId, RecipientMoodBonus);
        }

        if (rumorId > 0)
        {
            _dossierStore.ApplyVillageRumorMoodAndRelationBuff(
                effectiveSettlement,
                rumorId,
                RumorRelationBonus,
                RumorMoodBonus);
        }

        return true;
    }

    public static string? InferResourceFromDeficit(string? missingSummary)
    {
        if (string.IsNullOrWhiteSpace(missingSummary))
        {
            return null;
        }

        string lower = missingSummary.ToLowerInvariant();
        if (lower.Contains("firewood") || lower.Contains("wood") || lower.Contains("дров") || lower.Contains("дерев"))
        {
            return "Firewood";
        }

        if (lower.Contains("water") || lower.Contains("вод"))
        {
            return "Bucket with Water";
        }

        if (lower.Contains("food") || lower.Contains("еда") || lower.Contains("еды") || lower.Contains("пищ"))
        {
            return "Meat";
        }

        if (lower.Contains("tool") || lower.Contains("инструм") || lower.Contains("axe") || lower.Contains("топор"))
        {
            return "Stone Axe";
        }

        if (lower.Contains("repair") || lower.Contains("ремонт") || lower.Contains("почин") || lower.Contains("log") || lower.Contains("брев"))
        {
            return "Log";
        }

        if (lower.Contains("animal") || lower.Contains("животн") || lower.Contains("корм") || lower.Contains("feed"))
        {
            return "Animal Feed";
        }

        if (lower.Contains("straw") || lower.Contains("солом"))
        {
            return "Straw";
        }

        return null;
    }

    private static int InferDefaultCountForResource(string resourceName)
    {
        string lower = resourceName.ToLowerInvariant();
        if (lower.Contains("bucket") || lower.Contains("axe"))
        {
            return 2;
        }

        if (lower.Contains("firewood") || lower.Contains("straw"))
        {
            return 10;
        }

        return 5;
    }
}
