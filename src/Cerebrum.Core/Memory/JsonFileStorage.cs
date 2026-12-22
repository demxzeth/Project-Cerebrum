using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Cerebrum.Core.Memory;

/// <summary>
/// Shared thread-safe, atomic UTF-8 (no BOM) JSON file storage utilities for the Memory subsystem.
/// </summary>
public static class JsonFileStorage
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
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        object fileLock = GetLockForPath(fullPath);
        lock (fileLock)
        {
            if (!File.Exists(fullPath))
            {
                return null;
            }

            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream, Utf8NoBom);
                    string json = reader.ReadToEnd();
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
                catch (IOException) when (attempt < 2)
                {
                    Thread.Sleep(25 * (attempt + 1));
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

            return null;
        }
    }

    public static void WriteAtomic<T>(string fullPath, T value)
    {
        object fileLock = GetLockForPath(fullPath);
        lock (fileLock)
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
                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                using (var writer = new StreamWriter(stream, Utf8NoBom))
                {
                    writer.Write(json);
                }

                for (int attempt = 0; attempt < 6; attempt++)
                {
                    try
                    {
                        File.Move(tempPath, fullPath, overwrite: true);
                        return;
                    }
                    catch (Exception ex) when (attempt < 5 && (ex is IOException or UnauthorizedAccessException))
                    {
                        Thread.Sleep(30 * (attempt + 1));
                    }
                    catch (Exception ex) when (attempt == 5 && (ex is IOException or UnauthorizedAccessException))
                    {
                        File.Copy(tempPath, fullPath, overwrite: true);
                        return;
                    }
                }
            }
            catch
            {
                throw;
            }
            finally
            {
                TryDeleteFileQuietly(tempPath);
            }
        }
    }

    /// <summary>
    /// Removes stale <c>*.tmp</c> files left behind by interrupted atomic writes.
    /// </summary>
    public static int CleanupStaleTempFiles(string directory, bool recursive = true)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return 0;
        }

        int removed = 0;
        SearchOption option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        try
        {
            foreach (string tmpPath in Directory.EnumerateFiles(directory, "*.tmp", option))
            {
                if (TryDeleteFileQuietly(tmpPath))
                {
                    removed++;
                }
            }
        }
        catch
        {
            // Best-effort cleanup; ignore directory enumeration errors.
        }

        return removed;
    }

    private static bool TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch
        {
            // Ignore locked or already-removed temp files.
        }

        return false;
    }
}
