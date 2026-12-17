using System.Text.Json;

namespace Cerebrum.Core.Memory;

/// <summary>
/// Maps save slot names and save files to isolated per-campaign storage directory IDs (<c>saves/campaign_index.json</c>)
/// so starting a new campaign never mixes NPC memories or dossiers with other playthroughs, even when
/// QuickSave / AutoSave / Continue bypasses slot-name parameters.
/// </summary>
public sealed class CampaignSessionTracker
{
    public const string IndexFileName = "campaign_index.json";

    private sealed class CampaignIndexState
    {
        public string? LastActiveCampaignId { get; set; }
        public Dictionary<string, string> SlotToCampaign { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
    private Dictionary<string, string> _slotToCampaign = new(StringComparer.OrdinalIgnoreCase);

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
            string baseId = $"campaign_{(now ?? DateTimeOffset.UtcNow):yyyyMMdd_HHmmss}";
            string candidate = baseId;
            int suffix = 2;

            while (_slotToCampaign.Values.Any(v => string.Equals(v, candidate, StringComparison.OrdinalIgnoreCase)) ||
                   Directory.Exists(Path.Combine(_savesRootDir, candidate)))
            {
                candidate = $"{baseId}_{suffix}";
                suffix++;
            }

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
        => ResolveForLoadedSlot(saveSlotName, saveFilePath: null);

    public string ResolveForLoadedSlot(string? saveSlotName, string? saveFilePath)
    {
        string? trimmedSlot = string.IsNullOrWhiteSpace(saveSlotName) ? null : saveSlotName.Trim();
        string? fileKey = ExtractFileSlotKey(saveFilePath);

        lock (_sync)
        {
            if (trimmedSlot is not null &&
                _slotToCampaign.TryGetValue(trimmedSlot, out string? bySlot) &&
                !string.IsNullOrWhiteSpace(bySlot))
            {
                if (!string.Equals(_lastActiveCampaignId, bySlot, StringComparison.OrdinalIgnoreCase))
                {
                    _lastActiveCampaignId = bySlot;
                    SaveIndexLocked();
                }

                return bySlot;
            }

            if (fileKey is not null &&
                _slotToCampaign.TryGetValue(fileKey, out string? byFile) &&
                !string.IsNullOrWhiteSpace(byFile))
            {
                if (trimmedSlot is not null &&
                    !string.Equals(trimmedSlot, MemoryPathResolver.DefaultSaveSlotId, StringComparison.OrdinalIgnoreCase))
                {
                    _slotToCampaign[trimmedSlot] = byFile;
                }

                _lastActiveCampaignId = byFile;
                SaveIndexLocked();
                return byFile;
            }

            bool isUnspecifiedOrDefault =
                trimmedSlot is null ||
                string.Equals(trimmedSlot, MemoryPathResolver.DefaultSaveSlotId, StringComparison.OrdinalIgnoreCase);

            if (isUnspecifiedOrDefault &&
                fileKey is null &&
                !string.IsNullOrWhiteSpace(_lastActiveCampaignId))
            {
                return _lastActiveCampaignId;
            }

            // If we got an unmapped QuickSave/Autosave after starting/playing a campaign, prefer an existing active campaign?
            // No: only map unmapped named slots if no active slot or if it's genuinely a pre-tracker save.
            string effectiveSlot = trimmedSlot ?? fileKey ?? MemoryPathResolver.DefaultSaveSlotId;
            if (string.Equals(effectiveSlot, MemoryPathResolver.DefaultSaveSlotId, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(_lastActiveCampaignId))
            {
                return _lastActiveCampaignId;
            }

            string sanitized = MemoryPathResolver.SanitizeSaveSlotId(effectiveSlot);
            _slotToCampaign[effectiveSlot] = sanitized;
            if (fileKey is not null && !string.Equals(fileKey, effectiveSlot, StringComparison.OrdinalIgnoreCase))
            {
                _slotToCampaign[fileKey] = sanitized;
            }

            _lastActiveCampaignId = sanitized;
            SaveIndexLocked();
            return sanitized;
        }
    }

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
                        _lastActiveCampaignId = string.IsNullOrWhiteSpace(state.LastActiveCampaignId)
                            ? null
                            : state.LastActiveCampaignId.Trim();
                        _slotToCampaign = state.SlotToCampaign != null
                            ? new Dictionary<string, string>(state.SlotToCampaign, StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        return;
                    }
                }

                var legacyMap = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions);
                if (legacyMap != null)
                {
                    _slotToCampaign = new Dictionary<string, string>(legacyMap, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch
            {
                _lastActiveCampaignId = null;
                _slotToCampaign = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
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
                SlotToCampaign = _slotToCampaign
            };
            string json = JsonSerializer.Serialize(state, JsonOptions);
            string tempPath = _indexFilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _indexFilePath, overwrite: true);
        }
        catch
        {
            // Ignore non-fatal persistence errors; in-memory mapping remains active.
        }
    }
}
