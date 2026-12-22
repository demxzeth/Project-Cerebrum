using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Cerebrum.Core.Contracts;

namespace Cerebrum.Core.Memory;

/// <summary>
/// Background dialogue history compression service.
/// When an NPC's unsummarized turn count exceeds <see cref="SummaryTriggerTurns"/>,
/// compresses older turns together with the previous rolling summary via <see cref="ILlmClient"/>
/// and optionally extracts durable memory facts into <see cref="IMemoryStore"/>.
/// All failures are isolated so background summarization never interrupts active gameplay or dialogue.
/// </summary>
public sealed class MemorySummarizer : IDisposable
{
    private const string SummaryHeader = "SUMMARY:";
    private const string FactsHeader = "FACTS:";
    private const string RumorHeader = "RUMOR:";
    private const string GlobalRumorHeader = "GLOBAL_RUMOR:";
    private const int MaxExtractedFactsPerPass = 3;
    private const int LocalRumorDecayDays = 7;
    private const int GlobalRumorDecayDays = 10;

    private readonly IMemoryStore _memoryStore;
    private readonly ILlmClient _llmClient;
    private readonly Action<string>? _logWarning;
    private readonly Func<int>? _summaryTriggerTurnsProvider;
    private readonly Func<int>? _keepRecentTurnsProvider;
    private readonly Func<string?>? _languageProvider;
    private readonly ConcurrentDictionary<string, byte> _inFlightNpcs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, Task> _backgroundTasks = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private long _nextTaskId;
    private int _disposed;

    public MemorySummarizer(
        IMemoryStore memoryStore,
        ILlmClient llmClient,
        int summaryTriggerTurns = 16,
        int keepRecentTurns = 8,
        bool extractMemoryFacts = true,
        Action<string>? logWarning = null,
        Func<int>? summaryTriggerTurnsProvider = null,
        Func<int>? keepRecentTurnsProvider = null,
        Func<string?>? languageProvider = null)
    {
        _memoryStore = memoryStore ?? throw new ArgumentNullException(nameof(memoryStore));
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));

        if (summaryTriggerTurns < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(summaryTriggerTurns), "Trigger threshold must be at least 2 turns.");
        }

        if (keepRecentTurns < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keepRecentTurns), "Keep recent turns cannot be negative.");
        }

        _defaultSummaryTriggerTurns = summaryTriggerTurns;
        _defaultKeepRecentTurns = Math.Min(keepRecentTurns, summaryTriggerTurns - 1);
        ExtractMemoryFacts = extractMemoryFacts;
        _logWarning = logWarning;
        _summaryTriggerTurnsProvider = summaryTriggerTurnsProvider;
        _keepRecentTurnsProvider = keepRecentTurnsProvider;
        _languageProvider = languageProvider;
    }

    private readonly int _defaultSummaryTriggerTurns;
    private readonly int _defaultKeepRecentTurns;

    public int SummaryTriggerTurns => GetEffectiveSummaryTriggerTurns();

    public int KeepRecentTurns => GetEffectiveKeepRecentTurns(SummaryTriggerTurns);

    public bool ExtractMemoryFacts { get; }

    private int GetEffectiveSummaryTriggerTurns()
    {
        int raw = _summaryTriggerTurnsProvider?.Invoke() ?? _defaultSummaryTriggerTurns;
        return Math.Max(2, raw);
    }

    private int GetEffectiveKeepRecentTurns(int effectiveTriggerTurns)
    {
        int raw = _keepRecentTurnsProvider?.Invoke() ?? _defaultKeepRecentTurns;
        return Math.Clamp(raw, 0, effectiveTriggerTurns - 1);
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Returns true when the NPC has accumulated enough unsummarized turns to warrant compression.
    /// </summary>
    public bool ShouldSummarize(string npcId)
    {
        if (IsDisposed || JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return false;
        }

        try
        {
            int triggerTurns = GetEffectiveSummaryTriggerTurns();
            int keepRecentTurns = GetEffectiveKeepRecentTurns(triggerTurns);
            int totalTurns = _memoryStore.GetTurnCount(npcId);
            ConversationSummary? existing = _memoryStore.GetSummary(npcId);
            int lastUpdatedTurn = existing?.LastUpdatedTurn ?? 0;
            int unsummarizedTurns = totalTurns - lastUpdatedTurn;

            return unsummarizedTurns >= triggerTurns && (totalTurns - keepRecentTurns) > lastUpdatedTurn;
        }
        catch (Exception ex)
        {
            LogSafe($"Failed to check summarization threshold for NPC '{npcId}': {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Fires a non-blocking background summarization pass if the NPC has reached the threshold.
    /// Safe to call right after saving a dialogue turn; exceptions are never propagated.
    /// </summary>
    public void TriggerBackgroundSummarization(
        string npcId,
        string npcDisplayName,
        double currentInGameDay,
        CancellationToken cancellationToken = default,
        string? settlement = null,
        Func<bool>? isSessionStillValid = null,
        string? playerGuid = null,
        string? playerName = null)
    {
        if (IsDisposed || JsonFileStorage.IsEphemeralNpc(npcId) || _inFlightNpcs.ContainsKey(npcId))
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested || (isSessionStillValid is not null && !isSessionStillValid()))
        {
            return;
        }

        long taskId = Interlocked.Increment(ref _nextTaskId);
        Task task = Task.Run(
            () => TrySummarizeIfNeededAsync(
                npcId,
                npcDisplayName,
                currentInGameDay,
                cancellationToken,
                settlement,
                isSessionStillValid,
                playerGuid,
                playerName),
            CancellationToken.None);

        _backgroundTasks[taskId] = task;
        _ = task.ContinueWith(
            (_, state) => _backgroundTasks.TryRemove((long)state!, out Task? _),
            taskId,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        if (task.IsCompleted)
        {
            _backgroundTasks.TryRemove(taskId, out Task? _);
        }
    }

    /// <summary>
    /// Checks whether compression is needed and, if so, summarizes older turns and updates the memory store.
    /// Returns true if a new summary was persisted, or false if skipped or failed.
    /// </summary>
    public async Task<bool> TrySummarizeIfNeededAsync(
        string npcId,
        string npcDisplayName,
        double currentInGameDay,
        CancellationToken cancellationToken = default,
        string? settlement = null,
        Func<bool>? isSessionStillValid = null,
        string? playerGuid = null,
        string? playerName = null)
    {
        if (IsDisposed || JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return false;
        }

        if (!_inFlightNpcs.TryAdd(npcId, 0))
        {
            return false;
        }

        CancellationTokenSource? linkedCts = null;
        try
        {
            try
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            CancellationToken effectiveToken = linkedCts.Token;
            if (!CanPersist(effectiveToken, isSessionStillValid))
            {
                return false;
            }

            int triggerTurns = GetEffectiveSummaryTriggerTurns();
            int keepRecentTurns = GetEffectiveKeepRecentTurns(triggerTurns);
            int totalTurns = _memoryStore.GetTurnCount(npcId);
            ConversationSummary? existingSummary = _memoryStore.GetSummary(npcId);
            int lastUpdatedTurn = Math.Clamp(existingSummary?.LastUpdatedTurn ?? 0, 0, totalTurns);
            int unsummarizedTurns = totalTurns - lastUpdatedTurn;

            if (unsummarizedTurns < triggerTurns)
            {
                return false;
            }

            int compressUpToTurn = totalTurns - keepRecentTurns;
            int turnsToCompressCount = compressUpToTurn - lastUpdatedTurn;
            if (turnsToCompressCount <= 0)
            {
                return false;
            }

            // Retrieve all turns in chronological order and slice the unsummarized older window.
            IReadOnlyList<DialogueTurnRecord> allTurns = _memoryStore.GetRecentTurns(npcId, totalTurns);
            if (allTurns.Count < compressUpToTurn)
            {
                compressUpToTurn = allTurns.Count;
                turnsToCompressCount = compressUpToTurn - lastUpdatedTurn;
                if (turnsToCompressCount <= 0)
                {
                    return false;
                }
            }

            var turnsToCompress = new List<DialogueTurnRecord>(turnsToCompressCount);
            for (int i = lastUpdatedTurn; i < compressUpToTurn; i++)
            {
                turnsToCompress.Add(allTurns[i]);
            }

            IReadOnlyList<ChatMessage> prompt = BuildSummarizationPrompt(
                string.IsNullOrWhiteSpace(npcDisplayName) ? npcId : npcDisplayName.Trim(),
                existingSummary?.SummaryText,
                turnsToCompress);

            LlmCompletionResult result = await _llmClient
                .CompleteChatAsync(prompt, effectiveToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(result.Content))
            {
                return false;
            }

            ParsedSummaryResponse parsed = ParseResponse(result.Content);
            if (string.IsNullOrWhiteSpace(parsed.SummaryText))
            {
                return false;
            }

            if (!CanPersist(effectiveToken, isSessionStillValid))
            {
                return false;
            }

            _memoryStore.UpsertSummary(npcId, parsed.SummaryText, compressUpToTurn);

            if (ExtractMemoryFacts && parsed.Facts.Count > 0 && CanPersist(effectiveToken, isSessionStillValid))
            {
                PersistExtractedFacts(npcId, parsed.Facts, currentInGameDay, effectiveToken, isSessionStillValid, playerGuid, playerName);
            }

            if (parsed.Rumor is not null && CanPersist(effectiveToken, isSessionStillValid))
            {
                string effectiveSettlement = ResolveSettlement(settlement, turnsToCompress);
                int decayDays = parsed.Rumor.IsGlobal ? GlobalRumorDecayDays : LocalRumorDecayDays;
                int importance = parsed.Rumor.IsGlobal ? 6 : 4;
                _memoryStore.AddRumor(
                    effectiveSettlement,
                    npcId,
                    parsed.Rumor.Summary,
                    importance,
                    currentInGameDay,
                    decayDays,
                    parsed.Rumor.IsGlobal);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            LogSafe($"Background summarization failed for NPC '{npcId}': {ex.Message}");
            return false;
        }
        finally
        {
            linkedCts?.Dispose();
            _inFlightNpcs.TryRemove(npcId, out _);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        Task[] activeTasks = _backgroundTasks.Values.ToArray();
        if (activeTasks.Length > 0)
        {
            try
            {
                Task.WhenAll(activeTasks).Wait(1500);
            }
            catch
            {
                // Best-effort wait during shutdown.
            }
        }

        try
        {
            _disposeCts.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    private bool CanPersist(CancellationToken cancellationToken, Func<bool>? isSessionStillValid)
    {
        if (IsDisposed || cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (isSessionStillValid is not null)
        {
            try
            {
                return isSessionStillValid();
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    private IReadOnlyList<ChatMessage> BuildSummarizationPrompt(
        string npcDisplayName,
        string? previousSummary,
        IReadOnlyList<DialogueTurnRecord> turnsToCompress)
    {
        string targetLanguage = ResolveTargetLanguageName(_languageProvider?.Invoke());

        var systemBuilder = new StringBuilder();
        systemBuilder.AppendLine("You compress dialogue history between a player and a villager in Medieval Dynasty.");
        systemBuilder.AppendLine("Merge the previous summary (if any) with the newly archived dialogue turns into one concise factual summary (max 120 words).");
        systemBuilder.AppendLine("Preserve promises, favors, trade agreements, relationship changes, and personal details.");
        systemBuilder.AppendLine($"Write the summary text inside {SummaryHeader}, all fact descriptions inside {FactsHeader}, and any rumor text inside {RumorHeader}/{GlobalRumorHeader} in {targetLanguage}.");
        systemBuilder.AppendLine($"Keep the section headers ({SummaryHeader}, {FactsHeader}, {RumorHeader}, {GlobalRumorHeader}) and the word NONE strictly in English.");
        systemBuilder.AppendLine("Respond using this exact structure:");
        systemBuilder.AppendLine(SummaryHeader);
        systemBuilder.AppendLine("<concise rolling summary>");

        if (ExtractMemoryFacts)
        {
            systemBuilder.AppendLine(FactsHeader);
            systemBuilder.AppendLine("- <short_snake_case_key> | <one-sentence durable fact> | <importance 1-10>");
            systemBuilder.AppendLine($"Include at most {MaxExtractedFactsPerPass} genuinely important new facts, or NONE if there are none.");
        }

        systemBuilder.AppendLine("Optionally, if something genuinely newsworthy for other villagers occurred, add ONE line at the end:");
        systemBuilder.AppendLine($"{RumorHeader} <one-sentence local village rumor>");
        systemBuilder.AppendLine($"or {GlobalRumorHeader} <one-sentence valley-wide rumor>");

        var userBuilder = new StringBuilder();
        userBuilder.AppendLine($"NPC: {npcDisplayName}");
        if (!string.IsNullOrWhiteSpace(previousSummary))
        {
            userBuilder.AppendLine();
            userBuilder.AppendLine("Previous summary:");
            userBuilder.AppendLine(previousSummary.Trim());
        }

        userBuilder.AppendLine();
        userBuilder.AppendLine("Dialogue turns to archive:");
        foreach (DialogueTurnRecord turn in turnsToCompress)
        {
            string speaker = string.Equals(turn.SpeakerType, "Npc", StringComparison.OrdinalIgnoreCase)
                ? npcDisplayName
                : turn.SpeakerType;
            userBuilder.AppendLine($"[Day {turn.InGameDay.ToString("0.#", CultureInfo.InvariantCulture)}] {speaker}: {turn.MessageText}");
        }

        return new[]
        {
            new ChatMessage(ChatRole.System, systemBuilder.ToString().Trim()),
            new ChatMessage(ChatRole.User, userBuilder.ToString().Trim())
        };
    }

    private void PersistExtractedFacts(
        string npcId,
        IReadOnlyList<ExtractedFact> extractedFacts,
        double currentInGameDay,
        CancellationToken cancellationToken,
        Func<bool>? isSessionStillValid,
        string? playerGuid = null,
        string? playerName = null)
    {
        IReadOnlyList<NpcMemoryFact> existingMemories = _memoryStore.GetMemories(npcId, limit: 64);
        var existingKeys = new HashSet<string>(
            existingMemories.Select(m => m.FactKey),
            StringComparer.OrdinalIgnoreCase);

        int addedCount = 0;
        foreach (ExtractedFact fact in extractedFacts)
        {
            if (addedCount >= MaxExtractedFactsPerPass || !CanPersist(cancellationToken, isSessionStillValid))
            {
                break;
            }

            if (existingKeys.Contains(fact.FactKey))
            {
                continue;
            }

            _memoryStore.AddMemoryFact(
                npcId,
                fact.FactKey,
                fact.FactDescription,
                fact.Importance,
                currentInGameDay,
                playerGuid,
                playerName);

            existingKeys.Add(fact.FactKey);
            addedCount++;
        }
    }

    private static ParsedSummaryResponse ParseResponse(string rawContent)
    {
        var summaryLines = new List<string>();
        var factLines = new List<string>();
        ExtractedRumor? rumor = null;

        Section activeSection = Section.Summary;
        string[] lines = rawContent.Split(new[] { '\r', '\n' }, StringSplitOptions.None);

        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();

            if (TryStripPrefix(trimmed, GlobalRumorHeader, out string globalRumorText))
            {
                if (!IsEmptyOrNone(globalRumorText))
                {
                    rumor = new ExtractedRumor(globalRumorText, IsGlobal: true);
                }

                activeSection = Section.None;
                continue;
            }

            if (TryStripPrefix(trimmed, RumorHeader, out string localRumorText))
            {
                if (rumor is null && !IsEmptyOrNone(localRumorText))
                {
                    rumor = new ExtractedRumor(localRumorText, IsGlobal: false);
                }

                activeSection = Section.None;
                continue;
            }

            if (TryStripPrefix(trimmed, SummaryHeader, out string inlineSummary))
            {
                activeSection = Section.Summary;
                if (!string.IsNullOrWhiteSpace(inlineSummary))
                {
                    summaryLines.Add(inlineSummary);
                }

                continue;
            }

            if (TryStripPrefix(trimmed, FactsHeader, out string inlineFact))
            {
                activeSection = Section.Facts;
                if (!string.IsNullOrWhiteSpace(inlineFact))
                {
                    factLines.Add(inlineFact);
                }

                continue;
            }

            if (activeSection == Section.Summary)
            {
                summaryLines.Add(rawLine);
            }
            else if (activeSection == Section.Facts && !string.IsNullOrWhiteSpace(trimmed))
            {
                factLines.Add(trimmed);
            }
        }

        string summaryText = string.Join(Environment.NewLine, summaryLines).Trim();
        var facts = new List<ExtractedFact>();

        foreach (string rawLine in factLines)
        {
            string line = rawLine.Trim().TrimStart('-', '*', '•').Trim();
            if (IsEmptyOrNone(line))
            {
                continue;
            }

            string[] parts = line.Split('|', StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            string key = NormalizeFactKey(parts[0]);
            string description = parts[1];
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(description))
            {
                continue;
            }

            int importance = 5;
            if (parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedImportance))
            {
                importance = Math.Clamp(parsedImportance, 1, 10);
            }

            facts.Add(new ExtractedFact(key, description, importance));
            if (facts.Count >= MaxExtractedFactsPerPass)
            {
                break;
            }
        }

        return new ParsedSummaryResponse(summaryText, facts, rumor);
    }

    private static string ResolveSettlement(string? explicitSettlement, IReadOnlyList<DialogueTurnRecord> turns)
    {
        if (!string.IsNullOrWhiteSpace(explicitSettlement))
        {
            return explicitSettlement.Trim();
        }

        for (int i = turns.Count - 1; i >= 0; i--)
        {
            if (!string.IsNullOrWhiteSpace(turns[i].LocationId))
            {
                return turns[i].LocationId!.Trim();
            }
        }

        return "Valley";
    }

    private static bool TryStripPrefix(string line, string prefix, out string remainder)
    {
        if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            remainder = line[prefix.Length..].Trim();
            return true;
        }

        remainder = string.Empty;
        return false;
    }

    private static bool IsEmptyOrNone(string value) =>
        string.IsNullOrWhiteSpace(value) ||
        string.Equals(value.Trim(), "NONE", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeFactKey(string rawKey)
    {
        var builder = new StringBuilder(Math.Min(rawKey.Length, 48));
        bool lastUnderscore = false;

        foreach (char ch in rawKey.Trim().ToLowerInvariant())
        {
            if (builder.Length >= 48)
            {
                break;
            }

            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
                lastUnderscore = false;
            }
            else if (!lastUnderscore && builder.Length > 0)
            {
                builder.Append('_');
                lastUnderscore = true;
            }
        }

        return builder.ToString().Trim('_');
    }

    private static string ResolveTargetLanguageName(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return "Russian";
        }

        string normalized = languageCode.Trim().ToLowerInvariant();
        if (normalized.StartsWith("ru", StringComparison.Ordinal))
        {
            return "Russian";
        }

        if (normalized.StartsWith("en", StringComparison.Ordinal))
        {
            return "English";
        }

        return languageCode.Trim();
    }

    private void LogSafe(string message)
    {
        try
        {
            _logWarning?.Invoke(message);
        }
        catch
        {
            // Never allow logger callbacks to disrupt background memory operations.
        }
    }

    private enum Section
    {
        None,
        Summary,
        Facts
    }

    private sealed record ExtractedFact(string FactKey, string FactDescription, int Importance);

    private sealed record ExtractedRumor(string Summary, bool IsGlobal);

    private sealed record ParsedSummaryResponse(
        string SummaryText,
        IReadOnlyList<ExtractedFact> Facts,
        ExtractedRumor? Rumor);
}
