using System.Text;

namespace Cerebrum.Core.Memory;

/// <summary>
/// Resolves per-save sidecar SQLite database paths for Project Cerebrum
/// so dialogue memory is stored outside game save files (zero save bloat).
/// </summary>
public static class MemoryPathResolver
{
    public const string CampaignFileName = "campaign.json";
    public const string RumorsFileName = "rumors.json";
    public const string DatabaseFileName = CampaignFileName;
    public const string SavesDirectoryName = "saves";
    public const string DefaultSaveSlotId = "default";
    private const int MaxSlotNameLength = 64;

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// Sanitizes an arbitrary save slot identifier into a safe, portable directory name.
    /// Prevents path traversal, invalid filesystem characters, and reserved OS names.
    /// </summary>
    public static string SanitizeSaveSlotId(string? saveSlotId)
    {
        if (string.IsNullOrWhiteSpace(saveSlotId))
        {
            return DefaultSaveSlotId;
        }

        string trimmed = saveSlotId.Trim();
        var builder = new StringBuilder(Math.Min(trimmed.Length, MaxSlotNameLength));
        bool lastWasUnderscore = false;

        foreach (char ch in trimmed)
        {
            if (builder.Length >= MaxSlotNameLength)
            {
                break;
            }

            if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_')
            {
                builder.Append(ch);
                lastWasUnderscore = ch == '_';
            }
            else if (ch == '.')
            {
                // Avoid consecutive dots ("..") to prevent traversal patterns.
                if (builder.Length > 0 && builder[^1] != '.')
                {
                    builder.Append('.');
                    lastWasUnderscore = false;
                }
            }
            else if (!lastWasUnderscore && builder.Length > 0)
            {
                builder.Append('_');
                lastWasUnderscore = true;
            }
        }

        string sanitized = builder.ToString().Trim('_', '.');
        if (string.IsNullOrEmpty(sanitized) || sanitized is "." or "..")
        {
            return DefaultSaveSlotId;
        }

        string baseName = sanitized.Split('.')[0];
        if (ReservedWindowsNames.Contains(baseName))
        {
            sanitized = $"slot_{sanitized}";
            if (sanitized.Length > MaxSlotNameLength)
            {
                sanitized = sanitized[..MaxSlotNameLength].TrimEnd('_', '.');
            }
        }

        return string.IsNullOrEmpty(sanitized) ? DefaultSaveSlotId : sanitized;
    }

    /// <summary>
    /// Builds the per-save directory path: &lt;baseDataDir&gt;/saves/&lt;sanitizedSaveId&gt;.
    /// </summary>
    public static string ResolveSaveDirectory(string baseDataDir, string? saveSlotId)
    {
        if (string.IsNullOrWhiteSpace(baseDataDir))
        {
            throw new ArgumentException("Base data directory cannot be null or whitespace.", nameof(baseDataDir));
        }

        string savesRoot = Path.GetFullPath(Path.Combine(baseDataDir, SavesDirectoryName));
        string sanitizedSlot = SanitizeSaveSlotId(saveSlotId);
        string candidate = Path.GetFullPath(Path.Combine(savesRoot, sanitizedSlot));

        string normalizedRoot = savesRoot.EndsWith(Path.DirectorySeparatorChar)
            ? savesRoot
            : savesRoot + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Resolved save directory escaped base saves root: '{saveSlotId}'.");
        }

        return candidate;
    }

    /// <summary>
    /// Builds the campaign metadata file path: &lt;baseDataDir&gt;/saves/&lt;sanitizedSaveId&gt;/campaign.json.
    /// </summary>
    public static string ResolveDatabasePath(string baseDataDir, string? saveSlotId)
    {
        string saveDirectory = ResolveSaveDirectory(baseDataDir, saveSlotId);
        return Path.Combine(saveDirectory, CampaignFileName);
    }
}
