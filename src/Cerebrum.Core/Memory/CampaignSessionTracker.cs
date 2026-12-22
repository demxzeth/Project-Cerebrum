using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cerebrum.Core.Memory;

/// <summary>
/// Maps save slot names and save files to isolated per-campaign storage directory IDs (<c>saves/campaign_index.json</c>)
/// so starting a new campaign never mixes NPC memories or dossiers with other playthroughs, even when
/// QuickSave / AutoSave / Continue bypasses slot-name parameters.
/// </summary>
public sealed partial class CampaignSessionTracker
{
    public const string IndexFileName = "campaign_index.json";

    [GeneratedRegex(@"^save_[0-9a-f]{8}(_\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex CanonicalCampaignIdRegex();

    [GeneratedRegex(@"(?:^|\|)pop:(?<pop>-?\d+)\|rep:(?<rep>-?\d+)\|bld:(?<bld>-?\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintStatsRegex();

    private sealed class CampaignIndexState
    {
        public string? LastActiveCampaignId { get; set; }
        public string? LastActiveWorldFingerprint { get; set; }
        public Dictionary<string, string> SlotToCampaign { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> CampaignFingerprints { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();
    private readonly string _savesRootDir;
    private readonly string _indexFilePath;
    private string? _lastActiveCampaignId;
    private string? _lastActiveWorldFingerprint;
    private Dictionary<string, string> _slotToCampaign = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _campaignFingerprints = new(StringComparer.OrdinalIgnoreCase);

    public CampaignSessionTracker(string savesRootDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(savesRootDir);
        _savesRootDir = Path.GetFullPath(savesRootDir);
        _indexFilePath = Path.Combine(_savesRootDir, IndexFileName);
        LoadIndex();
    }

    public string? LastActiveCampaignId
    {
        get
        {
            lock (_sync)
            {
                return _lastActiveCampaignId;
            }
        }
    }

    public string CreateNewCampaign(DateTimeOffset? now = null)
    {
        lock (_sync)
        {
            string seed = $"new|{(now ?? DateTimeOffset.UtcNow):O}|{Guid.NewGuid():N}";
            string candidate = CreateIsolatedCampaignIdLocked(seed);
            _lastActiveCampaignId = candidate;
            SaveIndexLocked();
            return candidate;
        }
    }

    public void SetActiveCampaign(string? campaignId)
    {
        if (string.IsNullOrWhiteSpace(campaignId))
        {
            return;
        }

        string sanitized = MemoryPathResolver.SanitizeSaveSlotId(campaignId);
        lock (_sync)
        {
            if (string.Equals(_lastActiveCampaignId, sanitized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _lastActiveCampaignId = sanitized;
            SaveIndexLocked();
        }
    }

    public void BindSlotToCampaign(string saveSlotName, string campaignId)
    {
        if (string.IsNullOrWhiteSpace(saveSlotName) || string.IsNullOrWhiteSpace(campaignId))
        {
            return;
        }

        string key = saveSlotName.Trim();
        string sanitizedCampaignId = MemoryPathResolver.SanitizeSaveSlotId(campaignId);

        lock (_sync)
        {
            bool slotUnchanged = _slotToCampaign.TryGetValue(key, out string? existing) &&
                string.Equals(existing, sanitizedCampaignId, StringComparison.OrdinalIgnoreCase);
            bool activeUnchanged = string.Equals(_lastActiveCampaignId, sanitizedCampaignId, StringComparison.OrdinalIgnoreCase);

            if (slotUnchanged && activeUnchanged)
            {
                return;
            }

            _slotToCampaign[key] = sanitizedCampaignId;
            _lastActiveCampaignId = sanitizedCampaignId;
            SaveIndexLocked();
        }
    }

    public string ResolveCampaignForSlot(string? saveSlotName)
        => ResolveForLoadedSlot(saveSlotName, saveFilePath: null, worldFingerprint: null);

    public string ResolveForLoadedSlot(string? saveSlotName, string? saveFilePath)
        => ResolveForLoadedSlot(saveSlotName, saveFilePath, worldFingerprint: null);

    public static bool IsPlaceholderSlotName(string? slotName)
    {
        if (string.IsNullOrWhiteSpace(slotName))
        {
            return true;
        }

        string trimmed = slotName.Trim();
        return string.Equals(trimmed, "Save", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Quicksave_Label", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, MemoryPathResolver.DefaultSaveSlotId, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCanonicalCampaignId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && CanonicalCampaignIdRegex().IsMatch(id.Trim());

    public static bool IsPlaceholderFingerprint(string? worldFingerprint)
    {
        if (string.IsNullOrWhiteSpace(worldFingerprint))
        {
            return true;
        }

        Match match = FingerprintStatsRegex().Match(worldFingerprint.Trim());
        if (!match.Success)
        {
            return false;
        }

        int pop = int.Parse(match.Groups["pop"].Value);
        int rep = int.Parse(match.Groups["rep"].Value);
        int bld = int.Parse(match.Groups["bld"].Value);
        return pop <= 1 && rep == 0 && bld <= 0;
    }

    public string ResolveForLoadedSlot(string? saveSlotName, string? saveFilePath, string? worldFingerprint)
    {
        string? trimmedSlot = string.IsNullOrWhiteSpace(saveSlotName) ? null : saveSlotName.Trim();
        string? fileKey = ExtractFileSlotKey(saveFilePath);
        string? rawFp = string.IsNullOrWhiteSpace(worldFingerprint) ? null : worldFingerprint.Trim();
        bool fpIsPlaceholder = IsPlaceholderFingerprint(rawFp);
        string? cleanFp = fpIsPlaceholder ? null : rawFp;
        string? fpKey = cleanFp is null ? null : $"fp:{cleanFp}";
        bool fileIsLiteralSave = string.Equals(fileKey, "Save", StringComparison.OrdinalIgnoreCase);
        bool slotIsPlaceholder = IsPlaceholderSlotName(trimmedSlot);
        bool isQuickOrAutoFile = fileKey is not null &&
            (fileKey.Contains("quick", StringComparison.OrdinalIgnoreCase) ||
             fileKey.Contains("auto", StringComparison.OrdinalIgnoreCase));

        lock (_sync)
        {
            if (fpKey is not null &&
                _slotToCampaign.TryGetValue(fpKey, out string? byFp) &&
                !string.IsNullOrWhiteSpace(byFp) &&
                !IsPlaceholderCampaignId(byFp))
            {
                _campaignFingerprints[byFp] = cleanFp!;
                _lastActiveCampaignId = byFp;
                _lastActiveWorldFingerprint = cleanFp;
                SaveIndexLocked();
                return byFp;
            }

            if (cleanFp is not null)
            {
                foreach ((string cId, string storedFp) in _campaignFingerprints)
                {
                    if (!IsPlaceholderCampaignId(cId) &&
                        string.Equals(storedFp, cleanFp, StringComparison.OrdinalIgnoreCase))
                    {
                        _slotToCampaign[fpKey!] = cId;
                        _lastActiveCampaignId = cId;
                        _lastActiveWorldFingerprint = cleanFp;
                        SaveIndexLocked();
                        return cId;
                    }
                }
            }

            // If a quick/auto save (or unspecified file) loads a world whose reliable fingerprint conflicts
            // with the existing campaign, isolate it into a brand-new save_<8hex> campaign folder.
            if (cleanFp is not null && (isQuickOrAutoFile || fileKey is null))
            {
                string? existingCandidate = null;
                if (fileKey is not null &&
                    _slotToCampaign.TryGetValue(fileKey, out string? mappedFile) &&
                    !IsPlaceholderCampaignId(mappedFile))
                {
                    existingCandidate = mappedFile;
                }
                else if (!string.IsNullOrWhiteSpace(_lastActiveCampaignId) &&
                         !IsPlaceholderCampaignId(_lastActiveCampaignId))
                {
                    existingCandidate = _lastActiveCampaignId;
                }

                if (existingCandidate is not null &&
                    _campaignFingerprints.TryGetValue(existingCandidate, out string? knownFp) &&
                    !string.IsNullOrWhiteSpace(knownFp) &&
                    !IsPlaceholderFingerprint(knownFp) &&
                    !string.Equals(knownFp, cleanFp, StringComparison.OrdinalIgnoreCase))
                {
                    string isolatedId = CreateIsolatedCampaignIdLocked($"{fileKey ?? "save"}|{cleanFp}");
                    _campaignFingerprints[isolatedId] = cleanFp;
                    _slotToCampaign[fpKey!] = isolatedId;
                    if (fileKey is not null && isQuickOrAutoFile)
                    {
                        _slotToCampaign[fileKey] = isolatedId;
                    }

                    _lastActiveCampaignId = isolatedId;
                    _lastActiveWorldFingerprint = cleanFp;
                    SaveIndexLocked();
                    return isolatedId;
                }
            }

            if (trimmedSlot is not null && !slotIsPlaceholder &&
                _slotToCampaign.TryGetValue(trimmedSlot, out string? bySlot) &&
                !string.IsNullOrWhiteSpace(bySlot))
            {
                if (fpKey is not null)
                {
                    _slotToCampaign[fpKey] = bySlot;
                    _campaignFingerprints[bySlot] = cleanFp!;
                    _lastActiveWorldFingerprint = cleanFp;
                }

                _lastActiveCampaignId = bySlot;
                SaveIndexLocked();
                return bySlot;
            }

            if (fileKey is not null &&
                _slotToCampaign.TryGetValue(fileKey, out string? byFile) &&
                !string.IsNullOrWhiteSpace(byFile) &&
                (fileIsLiteralSave || !IsPlaceholderCampaignId(byFile)))
            {
                if (trimmedSlot is not null && !slotIsPlaceholder)
                {
                    _slotToCampaign[trimmedSlot] = byFile;
                }

                if (fpKey is not null)
                {
                    _slotToCampaign[fpKey] = byFile;
                    _campaignFingerprints[byFile] = cleanFp!;
                    _lastActiveWorldFingerprint = cleanFp;
                }

                _lastActiveCampaignId = byFile;
                SaveIndexLocked();
                return byFile;
            }

            bool isUnspecifiedOrPlaceholder = trimmedSlot is null || slotIsPlaceholder;
            bool hasValidActiveCampaign =
                !string.IsNullOrWhiteSpace(_lastActiveCampaignId) &&
                (!IsPlaceholderCampaignId(_lastActiveCampaignId) || fileIsLiteralSave);

            if (isUnspecifiedOrPlaceholder && fileKey is null && hasValidActiveCampaign)
            {
                if (cleanFp is not null)
                {
                    _campaignFingerprints[_lastActiveCampaignId!] = cleanFp;
                    _slotToCampaign[fpKey!] = _lastActiveCampaignId!;
                    _lastActiveWorldFingerprint = cleanFp;
                    SaveIndexLocked();
                }

                return _lastActiveCampaignId!;
            }

            string effectiveSlot = !slotIsPlaceholder
                ? trimmedSlot!
                : (fileKey ?? fpKey?.Replace(":", "_") ?? MemoryPathResolver.DefaultSaveSlotId);

            if (string.Equals(effectiveSlot, MemoryPathResolver.DefaultSaveSlotId, StringComparison.OrdinalIgnoreCase) &&
                hasValidActiveCampaign)
            {
                if (cleanFp is not null)
                {
                    _campaignFingerprints[_lastActiveCampaignId!] = cleanFp;
                    _slotToCampaign[fpKey!] = _lastActiveCampaignId!;
                    _lastActiveWorldFingerprint = cleanFp;
                    SaveIndexLocked();
                }

                return _lastActiveCampaignId!;
            }

            string newCampaignId = CreateIsolatedCampaignIdLocked(
                cleanFp is not null ? $"{effectiveSlot}|{cleanFp}" : effectiveSlot);

            if (!slotIsPlaceholder && trimmedSlot is not null)
            {
                _slotToCampaign[trimmedSlot] = newCampaignId;
            }
            else if (fileKey is not null)
            {
                _slotToCampaign[fileKey] = newCampaignId;
            }

            if (fileKey is not null && !string.Equals(fileKey, trimmedSlot, StringComparison.OrdinalIgnoreCase))
            {
                _slotToCampaign[fileKey] = newCampaignId;
            }

            if (fpKey is not null)
            {
                _slotToCampaign[fpKey] = newCampaignId;
                _campaignFingerprints[newCampaignId] = cleanFp!;
                _lastActiveWorldFingerprint = cleanFp;
            }

            _lastActiveCampaignId = newCampaignId;
            SaveIndexLocked();
            return newCampaignId;
        }
    }

    private string CreateIsolatedCampaignIdLocked(string seed)
    {
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        string shortHash = Convert.ToHexString(hashBytes, 0, 4).ToLowerInvariant();
        string candidate = $"{MemoryPathResolver.SaveFolderPrefix}{shortHash}";
        int suffix = 2;
        while (_campaignFingerprints.ContainsKey(candidate) ||
               _slotToCampaign.Values.Any(v => string.Equals(v, candidate, StringComparison.OrdinalIgnoreCase)) ||
               Directory.Exists(Path.Combine(_savesRootDir, candidate)))
        {
            candidate = $"{MemoryPathResolver.SaveFolderPrefix}{shortHash}_{suffix}";
            suffix++;
        }

        return candidate;
    }

    private static bool IsPlaceholderCampaignId(string? campaignId) =>
        string.IsNullOrWhiteSpace(campaignId) ||
        string.Equals(campaignId.Trim(), "Save", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(campaignId.Trim(), MemoryPathResolver.DefaultSaveSlotId, StringComparison.OrdinalIgnoreCase);

    private static string? ExtractFileSlotKey(string? saveFilePath)
    {
        if (string.IsNullOrWhiteSpace(saveFilePath))
        {
            return null;
        }

        try
        {
            string stem = Path.GetFileNameWithoutExtension(saveFilePath.Trim());
            return string.IsNullOrWhiteSpace(stem) ? null : stem;
        }
        catch
        {
            return null;
        }
    }

    private void LoadIndex()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(_indexFilePath))
                {
                    return;
                }

                string json = File.ReadAllText(_indexFilePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return;
                }

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                if (doc.RootElement.TryGetProperty(nameof(CampaignIndexState.SlotToCampaign), out _))
                {
                    var state = JsonSerializer.Deserialize<CampaignIndexState>(json, JsonOptions);
                    if (state != null)
                    {
                        var filteredSlots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (state.SlotToCampaign != null)
                        {
                            foreach ((string key, string value) in state.SlotToCampaign)
                            {
                                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
                                {
                                    continue;
                                }

                                if (key.StartsWith("fp:", StringComparison.OrdinalIgnoreCase) &&
                                    IsPlaceholderFingerprint(key[3..]))
                                {
                                    continue;
                                }

                                if (!ShouldKeepLoadedCampaignEntry(value))
                                {
                                    continue;
                                }

                                filteredSlots[key] = value.Trim();
                            }
                        }

                        var filteredFingerprints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (state.CampaignFingerprints != null)
                        {
                            foreach ((string campaignId, string fp) in state.CampaignFingerprints)
                            {
                                if (string.IsNullOrWhiteSpace(campaignId) ||
                                    IsPlaceholderFingerprint(fp) ||
                                    !ShouldKeepLoadedCampaignEntry(campaignId))
                                {
                                    continue;
                                }

                                filteredFingerprints[campaignId.Trim()] = fp.Trim();
                            }
                        }

                        _slotToCampaign = filteredSlots;
                        _campaignFingerprints = filteredFingerprints;
                        _lastActiveWorldFingerprint = IsPlaceholderFingerprint(state.LastActiveWorldFingerprint)
                            ? null
                            : state.LastActiveWorldFingerprint!.Trim();
                        _lastActiveCampaignId = !string.IsNullOrWhiteSpace(state.LastActiveCampaignId) &&
                                                ShouldKeepLoadedCampaignEntry(state.LastActiveCampaignId)
                            ? state.LastActiveCampaignId.Trim()
                            : null;
                        return;
                    }
                }

                var legacyMap = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions);
                if (legacyMap != null)
                {
                    var filteredLegacy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach ((string key, string value) in legacyMap)
                    {
                        if (!string.IsNullOrWhiteSpace(key) &&
                            !string.IsNullOrWhiteSpace(value) &&
                            ShouldKeepLoadedCampaignEntry(value))
                        {
                            filteredLegacy[key] = value.Trim();
                        }
                    }

                    _slotToCampaign = filteredLegacy;
                }
            }
            catch
            {
                _lastActiveCampaignId = null;
                _lastActiveWorldFingerprint = null;
                _slotToCampaign = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _campaignFingerprints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    private bool ShouldKeepLoadedCampaignEntry(string? campaignId)
    {
        if (IsPlaceholderCampaignId(campaignId))
        {
            return false;
        }

        string trimmed = campaignId!.Trim();
        if (IsCanonicalCampaignId(trimmed))
        {
            return true;
        }

        // Only keep non-canonical legacy IDs if their folder actually exists on disk with NPC dossiers.
        try
        {
            string folderName = MemoryPathResolver.FormatSaveFolderName(trimmed);
            string npcsDir = Path.Combine(_savesRootDir, folderName, NpcDossierStore.NpcsDirectoryName);
            if (Directory.Exists(npcsDir) && Directory.EnumerateFiles(npcsDir, "*.json").Any())
            {
                return true;
            }

            string rawNpcsDir = Path.Combine(_savesRootDir, trimmed, NpcDossierStore.NpcsDirectoryName);
            return Directory.Exists(rawNpcsDir) && Directory.EnumerateFiles(rawNpcsDir, "*.json").Any();
        }
        catch
        {
            return false;
        }
    }

    private void SaveIndexLocked()
    {
        try
        {
            Directory.CreateDirectory(_savesRootDir);
            var state = new CampaignIndexState
            {
                LastActiveCampaignId = _lastActiveCampaignId,
                LastActiveWorldFingerprint = _lastActiveWorldFingerprint,
                SlotToCampaign = _slotToCampaign,
                CampaignFingerprints = _campaignFingerprints
            };
            JsonFileStorage.WriteAtomic(_indexFilePath, state);
        }
        catch
        {
            // Ignore non-fatal persistence errors; in-memory mapping remains active.
        }
    }
}
