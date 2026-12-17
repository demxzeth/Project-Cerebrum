using Cerebrum.Core.Contracts;

namespace Cerebrum.Core.Gameplay;

public sealed class FavorQuestService
{
    private readonly CampaignLedger _ledger;

    public FavorQuestService(CampaignLedger ledger)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
    }

    public FavorQuestRecord CreateFavor(
        string giverNpcId,
        string giverName,
        string itemRowName,
        string itemDisplayName,
        int count,
        int rewardCoins,
        int durationDays,
        double currentDay)
    {
        int clampedCount = Math.Clamp(count, 1, 30);
        int clampedReward = Math.Clamp(rewardCoins, 10, 300);
        int clampedDays = Math.Clamp(durationDays, 1, 3);
        int reputationReward = Math.Clamp(5 + (clampedReward / 12), 5, 50);

        var favor = new FavorQuestRecord(
            QuestId: $"favor_{Guid.NewGuid():N}"[..16],
            GiverNpcId: giverNpcId.Trim(),
            GiverName: giverName.Trim(),
            ItemRowName: itemRowName.Trim(),
            ItemDisplayName: string.IsNullOrWhiteSpace(itemDisplayName) ? itemRowName.Trim() : itemDisplayName.Trim(),
            RequiredCount: clampedCount,
            RewardCoins: clampedReward,
            RewardReputation: reputationReward,
            CreatedDay: currentDay,
            DeadlineDay: currentDay + clampedDays,
            Completed: false);

        _ledger.UpsertFavor(favor);
        return favor;
    }

    public FavorQuestRecord? TryCompleteFavor(string giverNpcId) =>
        _ledger.CompleteFavor(giverNpcId);
}

public sealed class LoanService
{
    private readonly CampaignLedger _ledger;

    public LoanService(CampaignLedger ledger)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
    }

    public bool TryIssueLoan(
        string creditorNpcId,
        string creditorName,
        int principal,
        int interestPercent,
        double currentDay,
        out LoanRecord? issuedLoan,
        out string? refusalReasonKey)
    {
        issuedLoan = null;
        refusalReasonKey = null;

        int clampedPrincipal = Math.Clamp(principal, 20, 500);
        int clampedInterest = Math.Clamp(interestPercent, 15, 25);
        int amountDue = (int)Math.Ceiling(clampedPrincipal * (1.0 + (clampedInterest / 100.0)));

        issuedLoan = new LoanRecord(
            LoanId: $"loan_{Guid.NewGuid():N}"[..15],
            CreditorNpcId: creditorNpcId.Trim(),
            CreditorName: creditorName.Trim(),
            Principal: clampedPrincipal,
            AmountDue: amountDue,
            DueDay: currentDay + 6.0,
            IsOverdue: false,
            Repaid: false);

        _ledger.AddLoan(issuedLoan);
        return true;
    }

    public int ProcessOverdueLoans(double currentDay, IMemoryStore? memoryStore, string? settlement = null, string? language = null)
    {
        IReadOnlyList<LoanRecord> newlyOverdue = _ledger.MarkOverdueLoans(currentDay);
        if (newlyOverdue.Count == 0 || memoryStore is null)
        {
            return newlyOverdue.Count;
        }

        bool isRu = Localization.CerebrumStrings.IsRussian(language);
        foreach (LoanRecord loan in newlyOverdue)
        {
            string rumor = isRu
                ? $"По долине пошёл слух, что путник задолжал {loan.AmountDue} монет жителю по имени {loan.CreditorName} и вовремя не расплатился."
                : $"Word spread across the valley that the traveler owes {loan.AmountDue} coins to {loan.CreditorName} and missed the repayment deadline.";

            try
            {
                memoryStore.AddRumor(
                    string.IsNullOrWhiteSpace(settlement) ? "Valley" : settlement,
                    loan.CreditorNpcId,
                    rumor,
                    importance: 7,
                    createdDay: currentDay,
                    decayDays: 7,
                    isGlobal: true);
            }
            catch
            {
                // Ignore if memory store is not initialized yet.
            }
        }

        return newlyOverdue.Count;
    }
}

public sealed class VillageIncidentDirector
{
    private static readonly (string RuSummary, string EnSummary, string[] RuClues, string[] EnClues)[] IncidentTemplates =
    [
        (
            "Ночью со склада пропал мешок муки и пара медных серпов.",
            "A sack of flour and two copper sickles vanished from storage overnight.",
            ["видел(а), как виновник крался к продовольственному складу перед рассветом.", "слышал(а) глухой звон металла у амбара глубокой ночью."],
            ["saw the culprit sneaking near the food storage before dawn.", "heard clinking tools near the barn late at night."]
        ),
        (
            "Кто-то затоптал свежие грядки и сломал поливальную кадку у колодца.",
            "Someone trampled the fresh vegetable beds and broke the watering tub by the well.",
            ["заметил(а) грязные следы от грядок прямо к дому виновника.", "слышал(а) сердитую ругань у колодца после заката."],
            ["noticed muddy footprints leading straight from the garden toward the culprit's house.", "heard angry muttering near the well after sunset."]
        ),
        (
            "Из дровяного сарая исчезли лучшие железные топоры, оставив занозы и опилки.",
            "The finest iron axes went missing from the woodshed, leaving fresh splinters behind.",
            ["видел(а), как виновник прятал тяжёлый свёрток в брезент у лесопилки.", "помнит, что виновник весь день жаловался на нехватку инструментов."],
            ["saw the culprit wrapping something heavy near the woodshed.", "remembers the culprit complaining loudly about missing tools all day."]
        )
    ];

    private readonly CampaignLedger _ledger;

    public VillageIncidentDirector(CampaignLedger ledger)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
    }

    public VillageIncidentRecord? TryGenerateSeasonalIncident(
        int year,
        string season,
        IReadOnlyList<(string NpcId, string DisplayName)> residents,
        string? language = null,
        Random? random = null)
    {
        if (residents is null || residents.Count < 3 || _ledger.GetActiveIncident() is not null)
        {
            return null;
        }

        Random rng = random ?? Random.Shared;
        int templateIdx = rng.Next(IncidentTemplates.Length);
        var template = IncidentTemplates[templateIdx];

        var shuffled = residents.OrderBy(_ => rng.Next()).ToList();
        var culprit = shuffled[0];
        bool isRu = Localization.CerebrumStrings.IsRussian(language);

        var clues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < Math.Min(3, shuffled.Count); i++)
        {
            string clueBody = isRu
                ? template.RuClues[(i - 1) % template.RuClues.Length]
                : template.EnClues[(i - 1) % template.EnClues.Length];
            clues[shuffled[i].NpcId] = isRu
                ? $"{clueBody} (улика указывает на: {culprit.DisplayName})"
                : $"{clueBody} (clue points toward: {culprit.DisplayName})";
        }

        string summary = isRu ? template.RuSummary : template.EnSummary;
        return _ledger.GetOrCreateSeasonalIncident(year, season, () => new VillageIncidentRecord(
            IncidentId: $"inc_y{year}_{season}_{Guid.NewGuid():N}"[..20],
            Year: year,
            Season: season,
            Summary: summary,
            CulpritNpcId: culprit.NpcId,
            CulpritName: culprit.DisplayName,
            WitnessClues: clues,
            Resolved: false));
    }
}

public sealed class HeirUpbringingService
{
    private readonly CampaignLedger _ledger;

    public HeirUpbringingService(CampaignLedger ledger)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
    }

    public bool TryMentor(string skillName, string trait, double currentDay, out HeirUpbringingRecord updated)
    {
        string normalizedSkill = NormalizeSkill(skillName);
        return _ledger.RecordHeirLesson(normalizedSkill, trait, currentDay, xpAmount: 25.0f, out updated);
    }

    public static string NormalizeSkill(string? skillName) =>
        (skillName ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "extraction" or "mining" or "woodcutting" or "добыча" => "Extraction",
            "hunting" or "охота" => "Hunting",
            "farming" or "земледелие" or "фермерство" => "Farming",
            "diplomacy" or "дипломатия" => "Diplomacy",
            "survival" or "выживание" => "Survival",
            _ => "Production"
        };
}
