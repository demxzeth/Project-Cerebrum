namespace Cerebrum.Core.Contracts;

public interface ILlmClient : IDisposable
{
    Task<LlmCompletionResult> CompleteChatAsync(
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken = default);

    Task<LlmCompletionResult> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        Action<string> onDelta,
        CancellationToken cancellationToken = default);

    Task<LlmCompletionResult> CompleteChatAsync(
        IReadOnlyList<ChatMessage> messages,
        bool includeTools,
        CancellationToken cancellationToken = default)
        => CompleteChatAsync(messages, cancellationToken);

    Task<LlmCompletionResult> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        Action<string> onDelta,
        bool includeTools,
        CancellationToken cancellationToken = default)
        => StreamChatAsync(messages, onDelta, cancellationToken);
}

public interface IMemoryStore : IDisposable
{
    void Initialize(string databasePath, string campaignId, string? playerName = null);

    void AppendTurn(
        string npcId,
        string speakerType,
        string messageText,
        double inGameDay,
        string? locationId = null,
        string? speakerPlayerGuid = null,
        string? speakerPlayerName = null);

    IReadOnlyList<DialogueTurnRecord> GetRecentTurns(string npcId, int limit);

    int GetTurnCount(string npcId);

    ConversationSummary? GetSummary(string npcId);

    void UpsertSummary(string npcId, string summaryText, int lastUpdatedTurn);

    NpcMemoryFact AddMemoryFact(
        string npcId,
        string factKey,
        string factDescription,
        int importance,
        double recordedDay,
        string? playerGuid = null,
        string? playerName = null);

    IReadOnlyList<NpcMemoryFact> GetMemories(string npcId, int limit = 16);

    void MarkMemoriesDiscussed(string npcId, IEnumerable<string> shortUids, double discussedDay);

    VillageRumor AddRumor(
        string settlement,
        string sourceNpcId,
        string summary,
        int importance,
        double createdDay,
        int decayDays = 7,
        bool isGlobal = false);

    IReadOnlyList<VillageRumor> GetActiveRumors(
        string? settlement,
        double currentInGameDay,
        int limit = 3);
}
