using System.Text.Json;

namespace Cerebrum.Core.Coop;

/// <summary>
/// Stable per-installation player identity for co-op: a GUID persisted next to the mod
/// plus the in-game display name resolved at runtime (MCM override wins). Memory facts
/// and dialogue turns are attributed by GUID so NPCs never confuse one visitor for another.
/// </summary>
public sealed record PlayerIdentity(string Guid, string DisplayName);

public sealed class PlayerIdentityStore
{
    private const string IdentityFileName = "coop-identity.json";

    private readonly string _identityPath;
    private readonly Action<string>? _logInfo;
    private readonly Action<string>? _logWarn;
    private readonly object _lock = new();
    private string? _guid;

    public PlayerIdentityStore(string modDirectory, Action<string>? logInfo = null, Action<string>? logWarn = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modDirectory);
        _identityPath = Path.Combine(modDirectory, IdentityFileName);
        _logInfo = logInfo;
        _logWarn = logWarn;
    }

    /// <summary>Stable GUID for this installation (created and persisted on first use).</summary>
    public string Guid
    {
        get
        {
            lock (_lock)
            {
                return EnsureGuidLocked();
            }
        }
    }

    /// <summary>
    /// Resolves the current identity: MCM override &gt; in-game name (when sane) &gt; stored fallback.
    /// </summary>
    public PlayerIdentity Resolve(string? overrideName, string? inGameName)
    {
        string displayName = FirstUsableName(overrideName, inGameName) ?? "Player";
        return new PlayerIdentity(Guid, displayName.Trim());
    }

    private string EnsureGuidLocked()
    {
        if (!string.IsNullOrWhiteSpace(_guid))
        {
            return _guid;
        }

        try
        {
            if (File.Exists(_identityPath))
            {
                var existing = JsonSerializer.Deserialize<StoredIdentity>(File.ReadAllText(_identityPath));
                string? existingGuid = existing?.Guid;
                if (!string.IsNullOrWhiteSpace(existingGuid) && global::System.Guid.TryParse(existingGuid, out _))
                {
                    _guid = existingGuid.Trim();
                    return _guid;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logWarn?.Invoke($"[Cerebrum][Coop] Failed to read player identity file: {ex.Message}");
        }

        _guid = global::System.Guid.NewGuid().ToString("D");
        try
        {
            string? dir = Path.GetDirectoryName(_identityPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(_identityPath, JsonSerializer.Serialize(new StoredIdentity { Guid = _guid }));
            _logInfo?.Invoke($"[Cerebrum][Coop] Generated stable player GUID {_guid}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logWarn?.Invoke($"[Cerebrum][Coop] Failed to persist player identity file: {ex.Message}");
        }

        return _guid;
    }

    private static string? FirstUsableName(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            string trimmed = candidate.Trim();
            if (trimmed.StartsWith("BP_", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Default__", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("_C_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return trimmed;
        }

        return null;
    }

    private sealed class StoredIdentity
    {
        public string Guid { get; set; } = string.Empty;
    }
}
