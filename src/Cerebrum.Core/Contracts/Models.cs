namespace Cerebrum.Core.Contracts;

public enum ChatRole
{
    System,
    User,
    Assistant
}

public sealed record ChatMessage(ChatRole Role, string Content);

public sealed record LlmToolCallPayload(
    string Name,
    IReadOnlyDictionary<string, string> Arguments);

public sealed record LlmCompletionResult(
    string Content,
    int? PromptTokens = null,
    int? CompletionTokens = null,
    int? CachedPromptTokens = null,
    string? FinishReason = null,
    TimeSpan? TimeToFirstToken = null,
    TimeSpan? TotalDuration = null,
    string? ProviderUsed = null,
    bool UsedFallback = false,
    IReadOnlyList<LlmToolCallPayload>? NativeToolCalls = null);

public sealed record NpcRelationshipProfile(
    string TargetNpcId,
    string TargetDisplayName,
    int Score,
    string StatusTag = "neutral",
    string? LastReason = null,
    double UpdatedDay = 0);

public sealed record VillageTaskRecord(
    string TaskId,
    string GiverNpcId,
    string GiverName,
    string RecipientNpcId,
    string RecipientName,
    string RecipientRole,
    string ResourceName,
    int RequiredCount,
    double CreatedDay,
    double DeadlineDay,
    bool Completed,
    long RumorId = 0);

public sealed record NpcProfile(
    string NpcId,
    string DisplayName,
    string RoleOrOccupation = "Villager",
    string Settlement = "Valley",
    int Affection = 0,
    int Mood = 50,
    string? PersonalityHint = null,
    int? Age = null,
    string? Gender = null,
    string? FamilyRelation = null,
    bool KnowsPlayerName = false,
    string? KnownPlayerName = null,
    string? Thoughts = null,
    nint ActorPtr = 0,
    bool IsPlayerVillager = false,
    bool IsSpouse = false,
    bool IsChild = false,
    string? PartnerName = null,
    IReadOnlyList<string>? ChildrenNames = null,
    IReadOnlyDictionary<string, int>? Skills = null,
    bool IsMerchant = false,
    bool IsRoyalHerald = false,
    string? RelationshipTier = null,
    IReadOnlyList<KnownPlayerProfile>? KnownPlayers = null,
    string? CurrentPlayerGuid = null,
    string? CurrentPlayerDisplayName = null,
    int PlayerRelation = 0,
    IReadOnlyList<NpcRelationshipProfile>? NpcRelationships = null,
    bool IsPregnant = false,
    string? PregnantFamilyMemberName = null);

/// <summary>
/// A co-op visitor known to this NPC (one entry per player installation GUID).
/// </summary>
public sealed record KnownPlayerProfile(
    string Guid,
    string DisplayName,
    bool KnowsName = false);

public sealed record WorldContext(
    string SaveSlotId,
    string Season,
    int Year,
    int Day,
    string PlayerName = "Racimir",
    string? TimeOfDay = null,
    string? Weather = null,
    string? RegionName = null);

public sealed record DialogueTurnRecord(
    long Id,
    string NpcId,
    string SpeakerType, // "Player" or "Npc"
    string MessageText,
    double InGameDay,
    string? LocationId,
    DateTimeOffset CreatedAtUtc,
    string? SpeakerPlayerGuid = null,
    string? SpeakerPlayerName = null);

public sealed record NpcMemoryFact(
    long Id,
    string NpcId,
    string ShortUid,
    string FactKey,
    string FactDescription,
    int Importance,
    double RecordedDay,
    double? DiscussedDay,
    string? PlayerGuid = null,
    string? PlayerName = null);

public sealed record ConversationSummary(
    string NpcId,
    string SummaryText,
    int LastUpdatedTurn);

public sealed record PromptPayload(
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<NpcMemoryFact> InjectedMemories);

public sealed record VillageRumor(
    long Id,
    string Settlement,
    string SourceNpcId,
    string Summary,
    int Importance,
    double CreatedDay,
    int DecayDays,
    bool IsGlobal = false);

public sealed record InventoryItemSummary(
    string RowName,
    string DisplayName,
    int Count,
    float UnitWeightKg);

public sealed record PlayerSensoryContext(
    float HealthNormalized,
    float StaminaNormalized,
    float FoodNormalized,
    float WaterNormalized,
    float DirtinessNormalized,
    float Temperature,
    int Coins,
    float CurrentWeightKg,
    float MaxWeightKg,
    bool IsInCombat,
    bool IsMounted,
    IReadOnlyList<InventoryItemSummary> TopItems,
    IReadOnlyList<string>? EquippedItems = null);

public sealed record VillageConditionContext(
    string VillageName,
    int PopulationCount,
    int DynastyReputation,
    int TaxOwedCoins,
    bool IsPlayerVillager,
    IReadOnlyList<string> Alerts,
    float FoodStock = 0f,
    float FoodDemandPerDay = 0f,
    float WaterStock = 0f,
    float WaterDemandPerDay = 0f,
    float WoodStock = 0f,
    float WoodDemandPerDay = 0f,
    int TotalWorkers = 0,
    int MaxWorkers = 0,
    int BuildingCount = 0,
    int MaxBuildings = 0,
    string? DevelopmentStage = null,
    string? MissingSummary = null,
    int TaxDebtCoins = 0);

public sealed record NearbyListenerContext(
    string NpcId,
    string DisplayName,
    string Role,
    nint ActorPtr);

public sealed record ActiveGameplayContext(
    PlayerSensoryContext? Player = null,
    VillageConditionContext? Village = null,
    NearbyListenerContext? NearbyListener = null,
    string? ActiveFavorSummary = null,
    string? ActiveLoanSummary = null,
    string? ActiveIncidentClue = null,
    string? UpbringingSummary = null,
    string? PendingHailTopic = null,
    int CarriedItemsCount = 0,
    float CarriedWeightKg = 0f,
    string? NpcPossessionsSummary = null,
    string? NearbyNpcsSummary = null,
    string? ActiveVillageTaskSummary = null,
    string? VillageTaskOpportunitySummary = null);
