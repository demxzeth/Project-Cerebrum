using System.Text;
using System.Text.RegularExpressions;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;

namespace Cerebrum.Core.Prompts;

public sealed partial class DailyChatterGenerator : IDisposable
{
    public const int LinesPerDay = 10;

    private readonly ILlmClient _llmClient;
    private readonly CerebrumConfig _config;
    private readonly Func<CerebrumConfig> _configSnapshotProvider;
    private readonly Action<string>? _logInfo;
    private readonly Action<string>? _logWarn;
    private readonly SemaphoreSlim _generationGate = new(1, 1);
    private readonly object _poolSync = new();

    private DayCacheKey? _generatedDayKey;
    private readonly Queue<string> _dailyLines = new();
    private bool _disposed;

    public DailyChatterGenerator(
        ILlmClient llmClient,
        CerebrumConfig config,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null,
        Func<CerebrumConfig>? configSnapshotProvider = null)
    {
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _configSnapshotProvider = configSnapshotProvider ?? (() => _config);
        _logInfo = logInfo;
        _logWarn = logWarn;
    }

    public void Reset()
    {
        lock (_poolSync)
        {
            _generatedDayKey = null;
            _dailyLines.Clear();
        }
    }

    public bool HasAttemptedDay(WorldContext world)
    {
        ArgumentNullException.ThrowIfNull(world);
        var key = ToDayKey(world);

        lock (_poolSync)
        {
            return _generatedDayKey == key;
        }
    }

    public bool HasLinesForDay(WorldContext world)
    {
        ArgumentNullException.ThrowIfNull(world);
        var key = ToDayKey(world);

        lock (_poolSync)
        {
            return _generatedDayKey == key && _dailyLines.Count > 0;
        }
    }

    public bool TryDequeueLine(WorldContext world, out string line)
    {
        ArgumentNullException.ThrowIfNull(world);
        var key = ToDayKey(world);

        lock (_poolSync)
        {
            if (_generatedDayKey == key && _dailyLines.Count > 0)
            {
                line = _dailyLines.Dequeue();
                return true;
            }
        }

        line = string.Empty;
        return false;
    }

    public async Task<int> EnsureDailyPoolAsync(
        WorldContext world,
        IReadOnlyList<VillageRumor>? rumors = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(world);

        var key = ToDayKey(world);

        lock (_poolSync)
        {
            if (_generatedDayKey == key)
            {
                return _dailyLines.Count;
            }
        }

        await _generationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_poolSync)
            {
                if (_generatedDayKey == key)
                {
                    return _dailyLines.Count;
                }
            }

            var messages = BuildChatterPrompt(world, rumors);
            var result = await _llmClient
                .CompleteChatAsync(messages, cancellationToken)
                .ConfigureAwait(false);

            var parsedLines = ParseChatterLines(result.Content, LinesPerDay);

            lock (_poolSync)
            {
                _dailyLines.Clear();
                foreach (var item in parsedLines)
                {
                    _dailyLines.Enqueue(item);
                }

                _generatedDayKey = key;
            }

            _logInfo?.Invoke(
                $"DailyChatterGenerator cached {parsedLines.Count} ambient lines for Year {key.Year}, {key.Season}, Day {key.Day}.");
            return parsedLines.Count;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logWarn?.Invoke($"DailyChatterGenerator failed for Year {key.Year}, {key.Season}, Day {key.Day}: {ex.Message}");
            return 0;
        }
        finally
        {
            _generationGate.Release();
        }
    }

    public static IReadOnlyList<string> ParseChatterLines(string? rawText, int maxLines = LinesPerDay)
    {
        if (string.IsNullOrWhiteSpace(rawText) || maxLines <= 0)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>(maxLines);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in rawText.Split('\n'))
        {
            var cleaned = LeadingBulletRegex().Replace(rawLine.Trim(), string.Empty).Trim();
            cleaned = cleaned.Trim('"', '«', '»', '\'').Trim();
            if (cleaned.Length < 4)
            {
                continue;
            }

            if (seen.Add(cleaned))
            {
                result.Add(cleaned);
                if (result.Count >= maxLines)
                {
                    break;
                }
            }
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _generationGate.Dispose();
    }

    private IReadOnlyList<ChatMessage> BuildChatterPrompt(
        WorldContext world,
        IReadOnlyList<VillageRumor>? rumors)
    {
        var cfg = _configSnapshotProvider();
        var language = string.IsNullOrWhiteSpace(cfg.Language) ? "ru" : cfg.Language.Trim().ToLowerInvariant();
        var langRule = language.StartsWith("en", StringComparison.OrdinalIgnoreCase)
            ? "Write all lines in English."
            : $"Write all lines in language '{language}' (Russian if 'ru').";

        var systemPrompt =
            $"You write brief atmospheric ambient remarks spoken aloud by medieval villagers passing by in Medieval Dynasty.\n" +
            $"Generate exactly {LinesPerDay} distinct, grounded, 1-sentence remarks.\n" +
            $"Output one remark per line with NO numbering, NO quotes, and NO commentary.\n" +
            $"{langRule}";

        var userSb = new StringBuilder();
        userSb.Append("Season: ").Append(world.Season)
            .Append(" | Year: ").Append(world.Year)
            .Append(" | Day: ").AppendLine(world.Day.ToString());

        if (!string.IsNullOrWhiteSpace(world.TimeOfDay))
        {
            userSb.Append("Time of Day: ").AppendLine(world.TimeOfDay.Trim());
        }

        if (!string.IsNullOrWhiteSpace(world.Weather))
        {
            userSb.Append("Weather: ").AppendLine(world.Weather.Trim());
        }

        if (rumors is { Count: > 0 })
        {
            userSb.AppendLine("Current valley rumors (you may weave 1-3 of these naturally into some remarks):");
            foreach (var rumor in rumors.Take(3))
            {
                if (!string.IsNullOrWhiteSpace(rumor.Summary))
                {
                    userSb.Append("- ").AppendLine(rumor.Summary.Trim());
                }
            }
        }

        return
        [
            new ChatMessage(ChatRole.System, systemPrompt),
            new ChatMessage(ChatRole.User, userSb.ToString().Trim())
        ];
    }

    private static DayCacheKey ToDayKey(WorldContext world) =>
        new(
            (world.SaveSlotId ?? string.Empty).Trim(),
            world.Year,
            (world.Season ?? string.Empty).Trim().ToLowerInvariant(),
            world.Day);

    private readonly record struct DayCacheKey(string SaveSlotId, int Year, string Season, int Day);

    [GeneratedRegex(@"^(?:\d+[\.\)\-:]|\-|\*|•)\s*", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingBulletRegex();
}
