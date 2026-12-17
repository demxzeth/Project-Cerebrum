using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Cerebrum.Core.Memory;

/// <summary>
/// Shared thread-safe, atomic UTF-8 (no BOM) JSON file storage utilities for the Memory subsystem.
/// </summary>
internal static class JsonFileStorage
{
    public const string UnknownNpcId = "npc_unknown";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private static readonly ConcurrentDictionary<string, object> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool IsEphemeralNpc(string? npcId) =>
        string.IsNullOrWhiteSpace(npcId) ||
        string.Equals(npcId.Trim(), UnknownNpcId, StringComparison.OrdinalIgnoreCase);

    public static object GetLockForPath(string fullPath) =>
        PathLocks.GetOrAdd(Path.GetFullPath(fullPath), static _ => new object());

    public static T? ReadOrDefault<T>(string fullPath) where T : class
    {
        if (!File.Exists(fullPath))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(fullPath, Utf8NoBom);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void WriteAtomic<T>(string fullPath, T value)
    {
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonSerializer.Serialize(value, JsonOptions);
        string tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(tempPath, json, Utf8NoBom);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Ignore temp cleanup failures.
                }
            }

            throw;
        }
    }
}
