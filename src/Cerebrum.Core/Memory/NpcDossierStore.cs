using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Cerebrum.Core.Contracts;

namespace Cerebrum.Core.Memory;

public sealed class NpcInventoryItem
{
    public string RowName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int Count { get; set; }
}

/// <summary>
/// Persistent per-NPC JSON dossier capturing profile metadata, player introduction state,
/// internal thoughts, rolling summary, memory facts, dialogue history, and virtual possessions.
/// </summary>
public sealed class NpcDossier
{
    public string NpcId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int? Age { get; set; }
    public string? Gender { get; set; }
    public string RoleOrOccupation { get; set; } = "Villager";
    public string Settlement { get; set; } = "Valley";
    public string? PersonalityHint { get; set; }
    public int Affection { get; set; }
    public int Mood { get; set; } = 50;
    public int Coins { get; set; }
    public bool InventoryInitialized { get; set; }
    public List<NpcInventoryItem> Inventory { get; set; } = new();
    public bool KnowsPlayerName { get; set; }
    public string? KnownPlayerName { get; set; }
    public string? Thoughts { get; set; }
    public string? Summary { get; set; }
    public int SummaryLastUpdatedTurn { get; set; }
    public List<NpcMemoryFact> Memories { get; set; } = new();
    public List<DialogueTurnRecord> DialogueHistory { get; set; } = new();
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Returns a copy of <paramref name="profile"/> enriched with persisted introduction state and thoughts.
    /// </summary>
    public NpcProfile EnrichProfile(NpcProfile profile)
    {
        if (profile is null)
        {
            throw new ArgumentNullException(nameof(profile));
        }

        bool knowsName = KnowsPlayerName || profile.KnowsPlayerName;
        string? knownName = !string.IsNullOrWhiteSpace(KnownPlayerName)
            ? KnownPlayerName
            : profile.KnownPlayerName;
        string? thoughts = !string.IsNullOrWhiteSpace(Thoughts)
            ? Thoughts
            : profile.Thoughts;
        string? personalityHint = !string.IsNullOrWhiteSpace(profile.PersonalityHint)
            ? profile.PersonalityHint
            : (!NpcDossierStore.IsLegacyVillagerArchetypeHint(PersonalityHint) ? PersonalityHint : null);
        string relationshipTier = NpcDossierStore.ComputeRelationshipTier(
            Math.Max(Affection, profile.Affection),
            DialogueHistory.Count);

        return profile with
        {
            KnowsPlayerName = knowsName,
            KnownPlayerName = knownName,
            Thoughts = thoughts,
            PersonalityHint = personalityHint,
            RelationshipTier = relationshipTier
        };
    }
}

/// <summary>
/// Thread-safe per-NPC JSON dossier store saving readable UTF-8 (no BOM) files under
/// &lt;saveDir&gt;/npcs/&lt;sanitizedNpcId&gt;.json.
/// </summary>
public sealed class NpcDossierStore
{
    public const string NpcsDirectoryName = "npcs";

    private static readonly Regex RussianExplicitIntroRegex = new(
        @"(?:меня\s+зовут|зови\s+меня|называй\s+меня|мо[её]\s+имя(?:\s+—|\s+-|\s*:)?)\s*(?:—|-|:)?\s*([\p{L}][\p{L}'-]{1,24})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RussianDashIntroRegex = new(
        @"(?:^|[.!?,]\s*)(?:(?:привет|здравствуй|здравствуйте|добрый\s+\p{L}+)[,!]?\s+)?я\s*(?:—|-|:)\s*([\p{L}][\p{L}'-]{1,24})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RussianCapitalizedIntroRegex = new(
        @"(?:^|[.!?,]\s*)(?:(?:привет|здравствуй|здравствуйте)[,!]?\s+)?[Яя]\s+([\p{Lu}][\p{Ll}'-]{1,24})(?=$|[.!?,;\s])",
        RegexOptions.Compiled);

    private static readonly Regex EnglishExplicitIntroRegex = new(
        @"(?:my\s+name\s+is|call\s+me|i\s+am\s+called|name's)\s*(?:—|-|:)?\s*([\p{L}][\p{L}'-]{1,24})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EnglishCapitalizedIntroRegex = new(
        @"(?:^|[.!?,]\s*)(?:(?:hi|hello|hey)[,!]?\s+)?(?:[Ii]'m|[Ii]\s+am)\s+([\p{Lu}][\p{Ll}'-]{1,24})(?=$|[.!?,;\s])",
        RegexOptions.Compiled);

    private static readonly Regex IntroCueRegex = new(
        @"\b(зовут|имя|представ\p{L}*|прозыва\p{L}*|кличут|name|call\s+me|introduce|known\s+as)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> NonNameStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "путник", "странник", "незнакомец", "незнакомка", "торговец", "охотник",
        "крестьянин", "житель", "человек", "мужчина", "женщина", "парень", "девушка",
        "игрок", "гость", "друг", "сосед", "мастер", "кузнец", "фермер", "воин",
        "просто", "тут", "здесь", "новый", "новая", "местный", "местная",
        "stranger", "traveler", "traveller", "trader", "merchant", "hunter",
        "villager", "peasant", "player", "guest", "friend", "neighbor", "neighbour",
        "here", "just", "from", "not", "very", "really", "looking", "going", "trying", "new"
    };

    private readonly object _configLock = new();
    private string? _saveDirectory;

    public NpcDossierStore(string? saveDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(saveDirectory))
        {
            SetSaveDirectory(saveDirectory);
        }
    }

    /// <summary>
    /// Computes a human-readable relationship tier from NPC affection and dialogue turn count.
    /// </summary>
    public static string ComputeRelationshipTier(int affection, int dialogueTurnCount)
    {
        if (affection >= 75 && dialogueTurnCount >= 6)
        {
            return "Close Friend";
        }

        if (affection >= 45 && dialogueTurnCount >= 2)
        {
            return "Trusted Neighbor";
        }

        if (affection >= 15 || dialogueTurnCount >= 2)
        {
            return "Acquaintance";
        }

        return "Stranger";
    }

    public string? SaveDirectory
    {
        get
        {
            lock (_configLock)
            {
                return _saveDirectory;
            }
        }
    }

    public bool IsInitialized => !string.IsNullOrWhiteSpace(SaveDirectory);

    /// <summary>
    /// Builds a readable, deterministic, collision-safe persistent NPC identifier in the form
    /// <c>&lt;DisplayName&gt;_&lt;8-hex-hash&gt;</c> so per-NPC JSON files are human-readable while
    /// preventing same-name NPC collisions.
    /// </summary>
    public static string BuildReadableNpcId(string? rawPersistentId, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(rawPersistentId))
        {
            return "npc_unknown";
        }

        string trimmedRaw = rawPersistentId.Trim();
        if (string.Equals(trimmedRaw, "npc_unknown", StringComparison.OrdinalIgnoreCase))
        {
            return "npc_unknown";
        }

        string safeName = SanitizeReadablePrefix(displayName);
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(trimmedRaw));
        string shortHash = Convert.ToHexString(hashBytes, 0, 4).ToLowerInvariant();
        return string.IsNullOrEmpty(safeName) ? $"npc_{shortHash}" : $"{safeName}_{shortHash}";
    }

    private static string SanitizeReadablePrefix(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(displayName.Length, 32));
        bool lastUnderscore = false;
        foreach (char ch in displayName.Trim())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastUnderscore = false;
            }
            else if ((ch == ' ' || ch == '-' || ch == '_') && sb.Length > 0 && !lastUnderscore)
            {
                sb.Append('_');
                lastUnderscore = true;
            }

            if (sb.Length >= 32)
            {
                break;
            }
        }

        return sb.ToString().Trim('_');
    }

    /// <summary>
    /// Sets or switches the active save directory (e.g. on save load).
    /// </summary>
    public void SetSaveDirectory(string saveDirectory)
    {
        if (string.IsNullOrWhiteSpace(saveDirectory))
        {
            throw new ArgumentException("Save directory cannot be null or whitespace.", nameof(saveDirectory));
        }

        string fullPath = Path.GetFullPath(saveDirectory);
        lock (_configLock)
        {
            _saveDirectory = fullPath;
        }
    }

    /// <summary>
    /// Resolves &lt;saveDir&gt;/npcs/&lt;sanitizedNpcId&gt;.json for the given NPC.
    /// </summary>
    public string ResolveDossierPath(string npcId)
    {
        if (string.IsNullOrWhiteSpace(npcId))
        {
            throw new ArgumentException("NPC ID cannot be null or whitespace.", nameof(npcId));
        }

        string saveDir = EnsureSaveDirectory();
        string npcsRoot = Path.GetFullPath(Path.Combine(saveDir, NpcsDirectoryName));
        string sanitizedId = MemoryPathResolver.SanitizeSaveSlotId(npcId);
        string candidate = Path.GetFullPath(Path.Combine(npcsRoot, $"{sanitizedId}.json"));

        string normalizedRoot = npcsRoot.EndsWith(Path.DirectorySeparatorChar)
            ? npcsRoot
            : npcsRoot + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Resolved NPC dossier path escaped npcs root: '{npcId}'.");
        }

        return candidate;
    }

    /// <summary>
    /// Loads an existing dossier for <paramref name="profile"/> or creates and persists a new one.
    /// For ephemeral/unknown NPCs (<c>npc_unknown</c> or empty ID), returns an in-memory dossier without writing to disk.
    /// </summary>
    public NpcDossier LoadOrCreate(NpcProfile profile)
    {
        if (profile is null)
        {
            throw new ArgumentNullException(nameof(profile));
        }

        if (JsonFileStorage.IsEphemeralNpc(profile.NpcId))
        {
            return CreateFromProfile(profile);
        }

        string path = ResolveDossierPath(profile.NpcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier? existing = TryReadDossierLocked(path);
            if (existing is not null)
            {
                ApplyLiveProfileFields(existing, profile);
                return existing;
            }

            NpcDossier created = CreateFromProfile(profile);
            JsonFileStorage.WriteAtomic(path, created);
            return created;
        }
    }

    /// <summary>
    /// Persists the given <paramref name="dossier"/> atomically as readable UTF-8 JSON without BOM.
    /// No-ops for ephemeral/unknown NPCs.
    /// </summary>
    public void Save(NpcDossier dossier)
    {
        if (dossier is null)
        {
            throw new ArgumentNullException(nameof(dossier));
        }

        if (JsonFileStorage.IsEphemeralNpc(dossier.NpcId))
        {
            return;
        }

        string path = ResolveDossierPath(dossier.NpcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            JsonFileStorage.WriteAtomic(path, dossier);
        }
    }

    /// <summary>
    /// Marks that the NPC now knows the player's name and persists the updated dossier.
    /// For ephemeral/unknown NPCs, returns an in-memory dossier without writing to disk.
    /// </summary>
    public NpcDossier RecordIntroduction(string npcId, string playerName)
    {
        if (string.IsNullOrWhiteSpace(playerName))
        {
            throw new ArgumentException("Player name cannot be null or whitespace.", nameof(playerName));
        }

        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return new NpcDossier
            {
                NpcId = npcId?.Trim() ?? string.Empty,
                DisplayName = npcId?.Trim() ?? string.Empty,
                KnowsPlayerName = true,
                KnownPlayerName = playerName.Trim(),
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
        }

        string path = ResolveDossierPath(npcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier dossier = TryReadDossierLocked(path) ?? new NpcDossier
            {
                NpcId = npcId.Trim(),
                DisplayName = npcId.Trim()
            };

            dossier.KnowsPlayerName = true;
            dossier.KnownPlayerName = playerName.Trim();
            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;

            JsonFileStorage.WriteAtomic(path, dossier);
            return dossier;
        }
    }

    /// <summary>
    /// Updates only live profile metadata (and populates <see cref="NpcDossier.Thoughts"/> from
    /// <see cref="NpcDossier.Summary"/> if empty) under a single file lock, without overwriting or
    /// truncating <see cref="NpcDossier.Memories"/>, <see cref="NpcDossier.DialogueHistory"/>, or
    /// <see cref="NpcDossier.Summary"/>.
    /// For ephemeral/unknown NPCs, returns an in-memory dossier without writing to disk.
    /// </summary>
    public NpcDossier UpdateProfileMetadata(NpcProfile profile)
    {
        if (profile is null)
        {
            throw new ArgumentNullException(nameof(profile));
        }

        if (JsonFileStorage.IsEphemeralNpc(profile.NpcId))
        {
            return CreateFromProfile(profile);
        }

        string path = ResolveDossierPath(profile.NpcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier dossier = TryReadDossierLocked(path) ?? CreateFromProfile(profile);
            ApplyLiveProfileFields(dossier, profile);

            if (string.IsNullOrWhiteSpace(dossier.Thoughts) && !string.IsNullOrWhiteSpace(dossier.Summary))
            {
                dossier.Thoughts = dossier.Summary;
            }

            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            JsonFileStorage.WriteAtomic(path, dossier);
            return dossier;
        }
    }

    /// <summary>
    /// Synchronizes summary, memories, dialogue history, and optional thoughts from <paramref name="memoryStore"/>
    /// into the NPC's JSON dossier and saves it, without truncating or overwriting existing persisted data.
    /// For ephemeral/unknown NPCs, returns an in-memory dossier without writing to disk.
    /// </summary>
    public NpcDossier SyncFromMemoryStore(
        NpcProfile profile,
        IMemoryStore memoryStore,
        string? thoughts = null,
        int maxHistoryTurns = 100,
        int maxMemories = 64)
    {
        if (profile is null)
        {
            throw new ArgumentNullException(nameof(profile));
        }

        if (memoryStore is null)
        {
            throw new ArgumentNullException(nameof(memoryStore));
        }

        if (JsonFileStorage.IsEphemeralNpc(profile.NpcId))
        {
            NpcDossier ephemeral = CreateFromProfile(profile);
            if (!string.IsNullOrWhiteSpace(thoughts))
            {
                ephemeral.Thoughts = thoughts.Trim();
            }

            return ephemeral;
        }

        string path = ResolveDossierPath(profile.NpcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);

        lock (fileLock)
        {
            NpcDossier dossier = TryReadDossierLocked(path) ?? CreateFromProfile(profile);
            ApplyLiveProfileFields(dossier, profile);

            if (memoryStore is not JsonMemoryStore)
            {
                ConversationSummary? summary = memoryStore.GetSummary(profile.NpcId);
                if (summary is not null)
                {
                    if (!string.IsNullOrWhiteSpace(summary.SummaryText))
                    {
                        dossier.Summary = summary.SummaryText;
                    }

                    dossier.SummaryLastUpdatedTurn = summary.LastUpdatedTurn;
                }

                if (dossier.Memories.Count == 0)
                {
                    IReadOnlyList<NpcMemoryFact> memories = memoryStore.GetMemories(profile.NpcId, maxMemories);
                    if (memories.Count > 0)
                    {
                        dossier.Memories = new List<NpcMemoryFact>(memories);
                    }
                }

                if (dossier.DialogueHistory.Count == 0)
                {
                    IReadOnlyList<DialogueTurnRecord> history = memoryStore.GetRecentTurns(profile.NpcId, maxHistoryTurns);
                    if (history.Count > 0)
                    {
                        dossier.DialogueHistory = new List<DialogueTurnRecord>(history);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(thoughts))
            {
                dossier.Thoughts = thoughts.Trim();
            }
            else if (string.IsNullOrWhiteSpace(dossier.Thoughts) && !string.IsNullOrWhiteSpace(dossier.Summary))
            {
                dossier.Thoughts = dossier.Summary;
            }

            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;

            JsonFileStorage.WriteAtomic(path, dossier);
            return dossier;
        }
    }

    /// <summary>
    /// Detects whether the player introduced themselves by name in <paramref name="playerMessage"/>.
    /// Supports Russian and English introduction phrases as well as explicit mention of <paramref name="defaultPlayerName"/>.
    /// Returns the extracted name, or null if no self-introduction was detected.
    /// </summary>
    public static string? DetectPlayerSelfIntroduction(string? playerMessage, string? defaultPlayerName = null)
    {
        if (string.IsNullOrWhiteSpace(playerMessage))
        {
            return null;
        }

        string text = playerMessage.Trim();

        string? matched =
            TryExtractName(RussianExplicitIntroRegex, text) ??
            TryExtractName(EnglishExplicitIntroRegex, text) ??
            TryExtractName(RussianDashIntroRegex, text) ??
            TryExtractName(RussianCapitalizedIntroRegex, text) ??
            TryExtractName(EnglishCapitalizedIntroRegex, text);

        if (!string.IsNullOrWhiteSpace(matched))
        {
            return matched;
        }

        if (!string.IsNullOrWhiteSpace(defaultPlayerName))
        {
            string trimmedDefault = defaultPlayerName.Trim();
            var nameRegex = new Regex(
                $@"(?<!\p{{L}}){Regex.Escape(trimmedDefault)}(?!\p{{L}})",
                RegexOptions.IgnoreCase);

            if (nameRegex.IsMatch(text) && IntroCueRegex.IsMatch(text))
            {
                return trimmedDefault;
            }
        }

        return null;
    }

    private static string? TryExtractName(Regex pattern, string text)
    {
        Match match = pattern.Match(text);
        if (!match.Success || match.Groups.Count < 2)
        {
            return null;
        }

        string candidate = match.Groups[1].Value.Trim(' ', '\t', '.', ',', '!', '?', ':', ';', '"', '\'');
        if (candidate.Length < 2 || NonNameStopWords.Contains(candidate))
        {
            return null;
        }

        return candidate;
    }

    private static NpcDossier CreateFromProfile(NpcProfile profile) =>
        new()
        {
            NpcId = profile.NpcId,
            DisplayName = profile.DisplayName,
            Age = profile.Age,
            Gender = profile.Gender,
            RoleOrOccupation = profile.RoleOrOccupation,
            Settlement = profile.Settlement,
            PersonalityHint = profile.PersonalityHint,
            Affection = profile.Affection,
            Mood = profile.Mood,
            KnowsPlayerName = profile.KnowsPlayerName,
            KnownPlayerName = profile.KnownPlayerName,
            Thoughts = profile.Thoughts,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

    private static void ApplyLiveProfileFields(NpcDossier dossier, NpcProfile profile)
    {
        dossier.NpcId = profile.NpcId;
        if (!string.IsNullOrWhiteSpace(profile.DisplayName))
        {
            dossier.DisplayName = profile.DisplayName;
        }

        if (profile.Age.HasValue)
        {
            dossier.Age = profile.Age;
        }

        if (!string.IsNullOrWhiteSpace(profile.Gender))
        {
            dossier.Gender = profile.Gender;
        }

        if (!string.IsNullOrWhiteSpace(profile.RoleOrOccupation))
        {
            dossier.RoleOrOccupation = profile.RoleOrOccupation;
        }

        if (!string.IsNullOrWhiteSpace(profile.Settlement))
        {
            dossier.Settlement = profile.Settlement;
        }

        if (!string.IsNullOrWhiteSpace(profile.PersonalityHint))
        {
            dossier.PersonalityHint = profile.PersonalityHint;
        }
        else if (IsLegacyVillagerArchetypeHint(dossier.PersonalityHint))
        {
            dossier.PersonalityHint = null;
        }

        dossier.Affection = profile.Affection;
        dossier.Mood = profile.Mood;

        if (!dossier.KnowsPlayerName && profile.KnowsPlayerName)
        {
            dossier.KnowsPlayerName = true;
        }

        if (string.IsNullOrWhiteSpace(dossier.KnownPlayerName) && !string.IsNullOrWhiteSpace(profile.KnownPlayerName))
        {
            dossier.KnownPlayerName = profile.KnownPlayerName;
        }

        if (string.IsNullOrWhiteSpace(dossier.Thoughts) && !string.IsNullOrWhiteSpace(profile.Thoughts))
        {
            dossier.Thoughts = profile.Thoughts;
        }
    }

    private static NpcDossier? TryReadDossierLocked(string path)
    {
        NpcDossier? dossier = JsonFileStorage.ReadOrDefault<NpcDossier>(path);
        if (dossier is not null)
        {
            dossier.Memories ??= new List<NpcMemoryFact>();
            dossier.DialogueHistory ??= new List<DialogueTurnRecord>();
            dossier.Inventory ??= new List<NpcInventoryItem>();
            if (IsLegacyVillagerArchetypeHint(dossier.PersonalityHint))
            {
                dossier.PersonalityHint = null;
            }
        }

        return dossier;
    }

    internal static bool IsLegacyVillagerArchetypeHint(string? hint) =>
        !string.IsNullOrWhiteSpace(hint) &&
        hint.Contains("Snob", StringComparison.OrdinalIgnoreCase);

    public string GetPossessionsSummary(NpcProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (JsonFileStorage.IsEphemeralNpc(profile.NpcId))
        {
            var temp = CreateFromProfile(profile);
            SeedInventoryIfMissing(temp, profile);
            return FormatPossessionsSummary(temp);
        }

        string path = ResolveDossierPath(profile.NpcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);
        lock (fileLock)
        {
            NpcDossier dossier = TryReadDossierLocked(path) ?? CreateFromProfile(profile);
            bool seeded = SeedInventoryIfMissing(dossier, profile);
            if (seeded || !File.Exists(path))
            {
                dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
                JsonFileStorage.WriteAtomic(path, dossier);
            }

            return FormatPossessionsSummary(dossier);
        }
    }

    public bool TryConsumeNpcItem(NpcProfile profile, string itemNameOrRow, int count, out string matchedRowName)
    {
        matchedRowName = string.Empty;
        if (profile is null || string.IsNullOrWhiteSpace(itemNameOrRow) || count <= 0)
        {
            return false;
        }

        string needle = itemNameOrRow.Trim();

        if (JsonFileStorage.IsEphemeralNpc(profile.NpcId))
        {
            var temp = CreateFromProfile(profile);
            SeedInventoryIfMissing(temp, profile);
            return TryConsumeFromList(temp.Inventory, needle, count, out matchedRowName);
        }

        string path = ResolveDossierPath(profile.NpcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);
        lock (fileLock)
        {
            NpcDossier dossier = TryReadDossierLocked(path) ?? CreateFromProfile(profile);
            SeedInventoryIfMissing(dossier, profile);

            if (!TryConsumeFromList(dossier.Inventory, needle, count, out matchedRowName))
            {
                return false;
            }

            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            JsonFileStorage.WriteAtomic(path, dossier);
            return true;
        }
    }

    public void AddNpcItem(NpcProfile profile, string rowName, string displayName, int count)
    {
        if (profile is null || string.IsNullOrWhiteSpace(rowName) || count <= 0)
        {
            return;
        }

        if (JsonFileStorage.IsEphemeralNpc(profile.NpcId))
        {
            return;
        }

        string cleanRow = rowName.Trim();
        string cleanDisplay = string.IsNullOrWhiteSpace(displayName) ? cleanRow : displayName.Trim();
        string path = ResolveDossierPath(profile.NpcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);
        lock (fileLock)
        {
            NpcDossier dossier = TryReadDossierLocked(path) ?? CreateFromProfile(profile);
            SeedInventoryIfMissing(dossier, profile);

            NpcInventoryItem? existing = dossier.Inventory.FirstOrDefault(i =>
                string.Equals(i.RowName, cleanRow, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(i.DisplayName, cleanDisplay, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Count += count;
            }
            else
            {
                dossier.Inventory.Add(new NpcInventoryItem
                {
                    RowName = cleanRow,
                    DisplayName = cleanDisplay,
                    Count = count
                });
            }

            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            JsonFileStorage.WriteAtomic(path, dossier);
        }
    }

    public void UpdateAffectionAndMood(NpcProfile profile, int? affection, int? mood)
    {
        if (profile is null || JsonFileStorage.IsEphemeralNpc(profile.NpcId))
        {
            return;
        }

        string path = ResolveDossierPath(profile.NpcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);
        lock (fileLock)
        {
            NpcDossier dossier = TryReadDossierLocked(path) ?? CreateFromProfile(profile);
            ApplyLiveProfileFields(dossier, profile);
            if (affection.HasValue)
            {
                dossier.Affection = affection.Value;
            }

            if (mood.HasValue)
            {
                dossier.Mood = mood.Value;
            }

            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            JsonFileStorage.WriteAtomic(path, dossier);
        }
    }

    public bool TrySpendNpcCoins(NpcProfile profile, int amount, out int remainingCoins)
    {
        remainingCoins = 0;
        if (profile is null || amount <= 0)
        {
            return false;
        }

        if (JsonFileStorage.IsEphemeralNpc(profile.NpcId))
        {
            var temp = CreateFromProfile(profile);
            SeedInventoryIfMissing(temp, profile);
            if (temp.Coins < amount)
            {
                remainingCoins = temp.Coins;
                return false;
            }

            remainingCoins = temp.Coins - amount;
            return true;
        }

        string path = ResolveDossierPath(profile.NpcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);
        lock (fileLock)
        {
            NpcDossier dossier = TryReadDossierLocked(path) ?? CreateFromProfile(profile);
            SeedInventoryIfMissing(dossier, profile);
            if (dossier.Coins < amount)
            {
                remainingCoins = dossier.Coins;
                return false;
            }

            dossier.Coins -= amount;
            remainingCoins = dossier.Coins;
            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            JsonFileStorage.WriteAtomic(path, dossier);
            return true;
        }
    }

    public void AddNpcCoins(NpcProfile profile, int amount)
    {
        if (profile is null || amount <= 0 || JsonFileStorage.IsEphemeralNpc(profile.NpcId))
        {
            return;
        }

        string path = ResolveDossierPath(profile.NpcId);
        object fileLock = JsonFileStorage.GetLockForPath(path);
        lock (fileLock)
        {
            NpcDossier dossier = TryReadDossierLocked(path) ?? CreateFromProfile(profile);
            SeedInventoryIfMissing(dossier, profile);
            dossier.Coins = Math.Max(0, dossier.Coins + amount);
            dossier.UpdatedAtUtc = DateTimeOffset.UtcNow;
            JsonFileStorage.WriteAtomic(path, dossier);
        }
    }

    private static bool TryConsumeFromList(List<NpcInventoryItem> items, string needle, int count, out string matchedRowName)
    {
        matchedRowName = string.Empty;
        NpcInventoryItem? match = items.FirstOrDefault(i =>
            string.Equals(i.RowName, needle, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(i.DisplayName, needle, StringComparison.OrdinalIgnoreCase));

        match ??= items.FirstOrDefault(i =>
            i.RowName.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            i.DisplayName.Contains(needle, StringComparison.OrdinalIgnoreCase));

        if (match is null || match.Count < count)
        {
            return false;
        }

        matchedRowName = string.IsNullOrWhiteSpace(match.RowName) ? needle : match.RowName;
        match.Count -= count;
        if (match.Count <= 0)
        {
            items.Remove(match);
        }

        return true;
    }

    private static bool SeedInventoryIfMissing(NpcDossier dossier, NpcProfile profile)
    {
        if (dossier.InventoryInitialized)
        {
            return false;
        }

        dossier.Inventory ??= new List<NpcInventoryItem>();
        uint seed = ComputeStableSeed(profile.NpcId);
        bool isChild = profile.IsChild || profile.Age is <= 13;
        string role = profile.RoleOrOccupation ?? string.Empty;

        if (isChild)
        {
            dossier.Coins = (int)(seed % 5);
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Apple", DisplayName = "Apple", Count = 1 + (int)((seed >> 3) % 2) });
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Stick", DisplayName = "Stick", Count = 2 + (int)((seed >> 5) % 3) });
        }
        else if (role.Contains("Smith", StringComparison.OrdinalIgnoreCase) ||
                 role.Contains("Craft", StringComparison.OrdinalIgnoreCase) ||
                 role.Contains("Miner", StringComparison.OrdinalIgnoreCase))
        {
            dossier.Coins = 18 + (int)(seed % 28);
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "IronOre", DisplayName = "Iron Ore", Count = 2 + (int)((seed >> 2) % 3) });
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Stone", DisplayName = "Stone", Count = 3 + (int)((seed >> 4) % 4) });
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Firewood", DisplayName = "Firewood", Count = 2 + (int)((seed >> 6) % 3) });
        }
        else if (role.Contains("Merchant", StringComparison.OrdinalIgnoreCase) ||
                 role.Contains("Trader", StringComparison.OrdinalIgnoreCase) ||
                 role.Contains("Vendor", StringComparison.OrdinalIgnoreCase) ||
                 role.Contains("Innkeeper", StringComparison.OrdinalIgnoreCase))
        {
            dossier.Coins = 45 + (int)(seed % 65);
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Apple", DisplayName = "Apple", Count = 3 + (int)((seed >> 2) % 4) });
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Flatbread", DisplayName = "Flatbread", Count = 2 + (int)((seed >> 4) % 3) });
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Leather", DisplayName = "Leather", Count = 2 + (int)((seed >> 6) % 3) });
        }
        else
        {
            dossier.Coins = 8 + (int)(seed % 22);
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Apple", DisplayName = "Apple", Count = 1 + (int)((seed >> 2) % 3) });
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Flatbread", DisplayName = "Flatbread", Count = 1 + (int)((seed >> 4) % 2) });
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Stick", DisplayName = "Stick", Count = 2 + (int)((seed >> 6) % 4) });
            dossier.Inventory.Add(new NpcInventoryItem { RowName = "Stone", DisplayName = "Stone", Count = 1 + (int)((seed >> 8) % 3) });
        }

        dossier.InventoryInitialized = true;
        return true;
    }

    private static string FormatPossessionsSummary(NpcDossier dossier)
    {
        if (dossier.Inventory.Count == 0)
        {
            return $"Coins: {dossier.Coins} | Items: none";
        }

        string items = string.Join(", ", dossier.Inventory.Take(10).Select(i => $"{i.DisplayName} x{i.Count}"));
        return $"Coins: {dossier.Coins} | Items: {items}";
    }

    private static uint ComputeStableSeed(string? text)
    {
        uint hash = 2166136261u;
        if (string.IsNullOrEmpty(text))
        {
            return hash;
        }

        foreach (char ch in text)
        {
            hash ^= ch;
            hash *= 16777619u;
        }

        return hash;
    }

    private string EnsureSaveDirectory()
    {
        string? dir = SaveDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            throw new InvalidOperationException("NpcDossierStore save directory is not set. Pass it to the constructor or call SetSaveDirectory().");
        }

        return dir;
    }
}
