using System.Globalization;
using Cerebrum.Core.Contracts;

namespace Cerebrum.Core.Memory;

/// <summary>
/// Metadata persisted in &lt;saveDir&gt;/campaign.json for each save slot.
/// </summary>
public sealed class CampaignMetadata
{
    public string CampaignId { get; set; } = string.Empty;
    public string PlayerName { get; set; } = "Racimir";
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastPlayedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Thread-safe JSON-backed implementation of <see cref="IMemoryStore"/>.
/// Stores campaign metadata in <c>campaign.json</c>, per-NPC dossiers and dialogue history in
/// <c>npcs/&lt;sanitizedNpcId&gt;.json</c>, and settlement rumors in <c>rumors.json</c>.
/// </summary>
public sealed class JsonMemoryStore : IMemoryStore
{
    private readonly object _stateLock = new();
    private string? _saveDirectory;
    private string? _campaignId;
    private bool _disposed;

    public bool IsInitialized
    {
        get
        {
            lock (_stateLock)
            {
                return !_disposed && !string.IsNullOrWhiteSpace(_saveDirectory);
            }
        }
    }

    public string? SaveDirectory
    {
        get
        {
            lock (_stateLock)
            {
                return _saveDirectory;
            }
        }
    }

    public string? CampaignId
    {
        get
        {
            lock (_stateLock)
            {
                return _campaignId;
            }
        }
    }

    public void Initialize(string databasePath, string campaignId, string? playerName = null)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Save directory or campaign path cannot be null or whitespace.", nameof(databasePath));
        }

        if (string.IsNullOrWhiteSpace(campaignId))
        {
            throw new ArgumentException("Campaign ID cannot be null or whitespace.", nameof(campaignId));
        }

        string saveDirectory = ResolveSaveDirectoryFromPath(databasePath);
        string npcsDirectory = Path.Combine(saveDirectory, NpcDossierStore.NpcsDirectoryName);
        string campaignPath = Path.Combine(saveDirectory, MemoryPathResolver.CampaignFileName);

        lock (_stateLock)
        {
            ThrowIfDisposed();

            Directory.CreateDirectory(saveDirectory);
            Directory.CreateDirectory(npcsDirectory);

            object fileLock = JsonFileStorage.GetLockForPath(campaignPath);
            lock (fileLock)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                CampaignMetadata? existing = JsonFileStorage.ReadOrDefault<CampaignMetadata>(campaignPath);
                string effectivePlayerName = string.IsNullOrWhiteSpace(playerName)
                    ? (string.IsNullOrWhiteSpace(existing?.PlayerName) ? "Racimir" : existing.PlayerName)
                    : playerName.Trim();

                var metadata = new CampaignMetadata
                {
                    CampaignId = campaignId.Trim(),
                    PlayerName = effectivePlayerName,
                    CreatedAtUtc = existing?.CreatedAtUtc ?? now,
                    LastPlayedUtc = now
                };

                JsonFileStorage.WriteAtomic(campaignPath, metadata);
            }

            _saveDirectory = saveDirectory;
            _campaignId = campaignId.Trim();
        }
    }

    public void AppendTurn(
        string npcId,
        string speakerType,
        string messageText,
        double inGameDay,
        string? locationId = null,
        string? speakerPlayerGuid = null,
        string? speakerPlayerName = null)
    {
        if (string.IsNullOrWhiteSpace(speakerType))
        {
            throw new ArgumentException("Speaker type cannot be null or whitespace.", nameof(speakerType));
        }

        if (messageText is null)
        {
            throw new ArgumentNullException(nameof(messageText));
        }

        EnsureInitialized();
        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return;
        }

        string path = ResolveNpcDossierPath(npcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier dossier = LoadOrCreateDossierLocked(path, npcId);
            long nextId = dossier.DialogueHistory.Count == 0
                ? 1
                : dossier.DialogueHistory.Max(t => t.Id) + 1;

            dossier.DialogueHistory.Add(new DialogueTurnRecord(
                Id: nextId,
                NpcId: npcId.Trim(),
                SpeakerType: speakerType.Trim(),
                MessageText: messageText,
                InGameDay: inGameDay,
                LocationId: string.IsNullOrWhiteSpace(locationId) ? null : locationId.Trim(),
                CreatedAtUtc: DateTimeOffset.UtcNow,
                SpeakerPlayerGuid: string.IsNullOrWhiteSpace(speakerPlayerGuid) ? null : speakerPlayerGuid.Trim(),
                SpeakerPlayerName: string.IsNullOrWhiteSpace(speakerPlayerName) ? null : speakerPlayerName.Trim()));

            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            JsonFileStorage.WriteAtomic(path, dossier);
        }
    }

    public IReadOnlyList<DialogueTurnRecord> GetRecentTurns(string npcId, int limit)
    {
        EnsureInitialized();
        if (limit <= 0 || JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return Array.Empty<DialogueTurnRecord>();
        }

        string path = ResolveNpcDossierPath(npcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier? dossier = ReadDossierLocked(path);
            if (dossier is null || dossier.DialogueHistory.Count == 0)
            {
                return Array.Empty<DialogueTurnRecord>();
            }

            int count = dossier.DialogueHistory.Count;
            int startIndex = Math.Max(0, count - limit);
            var recent = new List<DialogueTurnRecord>(count - startIndex);
            for (int i = startIndex; i < count; i++)
            {
                recent.Add(dossier.DialogueHistory[i]);
            }

            return recent;
        }
    }

    public int GetTurnCount(string npcId)
    {
        EnsureInitialized();
        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return 0;
        }

        string path = ResolveNpcDossierPath(npcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier? dossier = ReadDossierLocked(path);
            return dossier?.DialogueHistory.Count ?? 0;
        }
    }

    public ConversationSummary? GetSummary(string npcId)
    {
        EnsureInitialized();
        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return null;
        }

        string path = ResolveNpcDossierPath(npcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier? dossier = ReadDossierLocked(path);
            if (dossier is null || dossier.Summary is null)
            {
                return null;
            }

            return new ConversationSummary(
                NpcId: string.IsNullOrWhiteSpace(dossier.NpcId) ? npcId.Trim() : dossier.NpcId,
                SummaryText: dossier.Summary,
                LastUpdatedTurn: dossier.SummaryLastUpdatedTurn);
        }
    }

    public void UpsertSummary(string npcId, string summaryText, int lastUpdatedTurn)
    {
        if (summaryText is null)
        {
            throw new ArgumentNullException(nameof(summaryText));
        }

        if (lastUpdatedTurn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lastUpdatedTurn), "Turn count cannot be negative.");
        }

        EnsureInitialized();
        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return;
        }

        string path = ResolveNpcDossierPath(npcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier dossier = LoadOrCreateDossierLocked(path, npcId);
            dossier.Summary = summaryText;
            dossier.SummaryLastUpdatedTurn = lastUpdatedTurn;
            if (!string.IsNullOrWhiteSpace(summaryText))
            {
                dossier.Thoughts = summaryText;
            }

            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            JsonFileStorage.WriteAtomic(path, dossier);
        }
    }

    public NpcMemoryFact AddMemoryFact(
        string npcId,
        string factKey,
        string factDescription,
        int importance,
        double recordedDay,
        string? playerGuid = null,
        string? playerName = null)
    {
        if (string.IsNullOrWhiteSpace(factKey))
        {
            throw new ArgumentException("Fact key cannot be null or whitespace.", nameof(factKey));
        }

        if (string.IsNullOrWhiteSpace(factDescription))
        {
            throw new ArgumentException("Fact description cannot be null or whitespace.", nameof(factDescription));
        }

        EnsureInitialized();
        int clampedImportance = Math.Clamp(importance, 1, 10);
        string trimmedKey = factKey.Trim();
        string trimmedDescription = factDescription.Trim();

        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return new NpcMemoryFact(
                Id: 0,
                NpcId: npcId?.Trim() ?? string.Empty,
                ShortUid: "m0",
                FactKey: trimmedKey,
                FactDescription: trimmedDescription,
                Importance: clampedImportance,
                RecordedDay: recordedDay,
                DiscussedDay: null);
        }

        string path = ResolveNpcDossierPath(npcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier dossier = LoadOrCreateDossierLocked(path, npcId);
            long nextId = dossier.Memories.Count == 0
                ? 1
                : dossier.Memories.Max(m => m.Id) + 1;
            string shortUid = GenerateNextShortUid(dossier.Memories);

            var fact = new NpcMemoryFact(
                Id: nextId,
                NpcId: npcId.Trim(),
                ShortUid: shortUid,
                FactKey: trimmedKey,
                FactDescription: trimmedDescription,
                Importance: clampedImportance,
                RecordedDay: recordedDay,
                DiscussedDay: null,
                PlayerGuid: string.IsNullOrWhiteSpace(playerGuid) ? null : playerGuid.Trim(),
                PlayerName: string.IsNullOrWhiteSpace(playerName) ? null : playerName.Trim());

            dossier.Memories.Add(fact);
            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            JsonFileStorage.WriteAtomic(path, dossier);
            return fact;
        }
    }

    public IReadOnlyList<NpcMemoryFact> GetMemories(string npcId, int limit = 16)
    {
        EnsureInitialized();
        if (limit <= 0 || JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return Array.Empty<NpcMemoryFact>();
        }

        string path = ResolveNpcDossierPath(npcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier? dossier = ReadDossierLocked(path);
            if (dossier is null || dossier.Memories.Count == 0)
            {
                return Array.Empty<NpcMemoryFact>();
            }

            return dossier.Memories
                .OrderByDescending(m => m.Importance)
                .ThenByDescending(m => m.Id)
                .Take(limit)
                .ToList();
        }
    }

    public void MarkMemoriesDiscussed(string npcId, IEnumerable<string> shortUids, double discussedDay)
    {
        if (shortUids is null)
        {
            throw new ArgumentNullException(nameof(shortUids));
        }

        EnsureInitialized();
        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return;
        }

        var uidSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string uid in shortUids)
        {
            if (!string.IsNullOrWhiteSpace(uid))
            {
                uidSet.Add(uid.Trim());
            }
        }

        if (uidSet.Count == 0)
        {
            return;
        }

        string path = ResolveNpcDossierPath(npcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier? dossier = ReadDossierLocked(path);
            if (dossier is null || dossier.Memories.Count == 0)
            {
                return;
            }

            bool modified = false;
            for (int i = 0; i < dossier.Memories.Count; i++)
            {
                NpcMemoryFact memory = dossier.Memories[i];
                if (uidSet.Contains(memory.ShortUid))
                {
                    dossier.Memories[i] = memory with { DiscussedDay = discussedDay };
                    modified = true;
                }
            }

            if (modified)
            {
                dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
                JsonFileStorage.WriteAtomic(path, dossier);
            }
        }
    }

    public VillageRumor AddRumor(
        string settlement,
        string sourceNpcId,
        string summary,
        int importance,
        double createdDay,
        int decayDays = 7,
        bool isGlobal = false)
    {
        if (string.IsNullOrWhiteSpace(sourceNpcId))
        {
            throw new ArgumentException("Source NPC ID cannot be null or whitespace.", nameof(sourceNpcId));
        }

        if (string.IsNullOrWhiteSpace(summary))
        {
            throw new ArgumentException("Rumor summary cannot be null or whitespace.", nameof(summary));
        }

        string rumorsPath = ResolveRumorsPath();
        string effectiveSettlement = string.IsNullOrWhiteSpace(settlement) ? "Valley" : settlement.Trim();
        string trimmedSourceNpcId = sourceNpcId.Trim();
        string trimmedSummary = summary.Trim();
        int clampedImportance = Math.Clamp(importance, 1, 10);
        int clampedDecayDays = Math.Max(1, decayDays);

        object fileLock = JsonFileStorage.GetLockForPath(rumorsPath);
        lock (fileLock)
        {
            List<VillageRumor> rumors = JsonFileStorage.ReadOrDefault<List<VillageRumor>>(rumorsPath) ?? new List<VillageRumor>();

            foreach (VillageRumor existing in rumors)
            {
                if ((existing.CreatedDay + existing.DecayDays) >= createdDay &&
                    string.Equals(existing.Settlement, effectiveSettlement, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(existing.Summary, trimmedSummary, StringComparison.OrdinalIgnoreCase))
                {
                    return existing;
                }
            }

            long nextId = rumors.Count == 0 ? 1 : rumors.Max(r => r.Id) + 1;
            var added = new VillageRumor(
                Id: nextId,
                Settlement: effectiveSettlement,
                SourceNpcId: trimmedSourceNpcId,
                Summary: trimmedSummary,
                Importance: clampedImportance,
                CreatedDay: createdDay,
                DecayDays: clampedDecayDays,
                IsGlobal: isGlobal);

            rumors.Add(added);
            JsonFileStorage.WriteAtomic(rumorsPath, rumors);
            return added;
        }
    }

    public IReadOnlyList<VillageRumor> GetActiveRumors(
        string? settlement,
        double currentInGameDay,
        int limit = 3)
    {
        EnsureInitialized();
        if (limit <= 0)
        {
            return Array.Empty<VillageRumor>();
        }

        string rumorsPath = ResolveRumorsPath();
        string? normalizedSettlement = string.IsNullOrWhiteSpace(settlement) ? null : settlement.Trim();
        object fileLock = JsonFileStorage.GetLockForPath(rumorsPath);

        lock (fileLock)
        {
            List<VillageRumor>? rumors = JsonFileStorage.ReadOrDefault<List<VillageRumor>>(rumorsPath);
            if (rumors is null || rumors.Count == 0)
            {
                return Array.Empty<VillageRumor>();
            }

            return rumors
                .Where(r => (r.CreatedDay + r.DecayDays) >= currentInGameDay)
                .Where(r => normalizedSettlement is null ||
                            r.IsGlobal ||
                            string.Equals(r.Settlement, normalizedSettlement, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.Importance)
                .ThenByDescending(r => r.CreatedDay)
                .ThenByDescending(r => r.Id)
                .Take(limit)
                .ToList();
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _saveDirectory = null;
            _campaignId = null;
            _disposed = true;
        }
    }

    private string EnsureInitialized()
    {
        lock (_stateLock)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(_saveDirectory))
            {
                throw new InvalidOperationException("JsonMemoryStore has not been initialized. Call Initialize() first.");
            }

            return _saveDirectory;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(JsonMemoryStore));
        }
    }

    private string ResolveNpcDossierPath(string npcId)
    {
        string saveDir = EnsureInitialized();
        return NpcDossierStore.ResolveDossierFilePath(saveDir, npcId);
    }

    private string ResolveLegacyNpcDossierPath(string npcId)
    {
        string saveDir = EnsureInitialized();
        return NpcDossierStore.ResolveLegacyDossierFilePath(saveDir, npcId);
    }

    private string ResolveRumorsPath()
    {
        string saveDir = EnsureInitialized();
        return Path.Combine(saveDir, MemoryPathResolver.RumorsFileName);
    }

    private static string ResolveSaveDirectoryFromPath(string databaseOrDirectoryPath)
    {
        string fullPath = Path.GetFullPath(databaseOrDirectoryPath.Trim());
        string fileName = Path.GetFileName(fullPath);

        if (string.Equals(fileName, MemoryPathResolver.CampaignFileName, StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                return parent;
            }
        }

        return fullPath;
    }

    private static NpcDossier? ReadDossierLocked(string path)
    {
        NpcDossier? dossier = NpcDossierStore.ReadDossierWithLegacyFallback(path, TryComputeLegacyPath(path));
        if (dossier is not null)
        {
            dossier.Memories ??= new List<NpcMemoryFact>();
            dossier.DialogueHistory ??= new List<DialogueTurnRecord>();
        }

        return dossier;
    }

    private static string? TryComputeLegacyPath(string newPath)
    {
        string? dir = Path.GetDirectoryName(newPath);
        string fileName = Path.GetFileNameWithoutExtension(newPath);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName))
        {
            return null;
        }

        int openParen = fileName.LastIndexOf(" (", StringComparison.Ordinal);
        if (openParen > 0 && fileName.EndsWith(')') && fileName.Length - openParen - 3 == 8)
        {
            string name = fileName[..openParen];
            string hash = fileName[(openParen + 2)..^1];
            return Path.Combine(dir, $"{name}_{hash}.json");
        }

        return null;
    }

    private static NpcDossier LoadOrCreateDossierLocked(string path, string npcId)
    {
        return ReadDossierLocked(path) ?? new NpcDossier
        {
            NpcId = npcId.Trim(),
            DisplayName = npcId.Trim(),
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private static string GenerateNextShortUid(IReadOnlyList<NpcMemoryFact> memories)
    {
        int maxNumber = 0;
        foreach (NpcMemoryFact fact in memories)
        {
            if (fact.ShortUid.Length >= 2 &&
                (fact.ShortUid[0] == 'm' || fact.ShortUid[0] == 'M') &&
                int.TryParse(fact.ShortUid.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) &&
                num > maxNumber)
            {
                maxNumber = num;
            }
        }

        return $"m{maxNumber + 1}";
    }
}
