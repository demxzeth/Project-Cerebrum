using Cerebrum.Core.Contracts;

namespace Cerebrum.Core.Memory;

/// <summary>
/// High-level facade for recording and querying local settlement and valley-wide rumors
/// backed by <see cref="IMemoryStore"/>.
/// </summary>
public sealed class RumorService
{
    private readonly IMemoryStore _memoryStore;
    private readonly Action<string>? _logInfo;

    public RumorService(IMemoryStore memoryStore, Action<string>? logInfo = null)
    {
        _memoryStore = memoryStore ?? throw new ArgumentNullException(nameof(memoryStore));
        _logInfo = logInfo;
    }

    /// <summary>
    /// Records a new rumor for a settlement (or the entire valley when <paramref name="isGlobal"/> is true).
    /// Returns the persisted rumor (or existing active duplicate), or null if input is invalid.
    /// </summary>
    public VillageRumor? RecordRumor(
        string settlement,
        string sourceNpcId,
        string summary,
        int importance,
        double currentInGameDay,
        int decayDays = 7,
        bool isGlobal = false)
    {
        if (string.IsNullOrWhiteSpace(sourceNpcId) || string.IsNullOrWhiteSpace(summary))
        {
            return null;
        }

        string effectiveSettlement = string.IsNullOrWhiteSpace(settlement) ? "Valley" : settlement.Trim();
        VillageRumor rumor = _memoryStore.AddRumor(
            effectiveSettlement,
            sourceNpcId.Trim(),
            summary.Trim(),
            importance,
            currentInGameDay,
            decayDays,
            isGlobal);

        string scope = rumor.IsGlobal ? "global" : rumor.Settlement;
        LogSafe($"Recorded {scope} rumor #{rumor.Id} from '{rumor.SourceNpcId}' (importance={rumor.Importance}, decay={rumor.DecayDays}d): {rumor.Summary}");
        return rumor;
    }

    /// <summary>
    /// Retrieves active rumors relevant to the given settlement (including global valley rumors).
    /// </summary>
    public IReadOnlyList<VillageRumor> GetRelevantRumors(
        string? settlement,
        double currentInGameDay,
        int limit = 3)
    {
        if (limit <= 0)
        {
            return Array.Empty<VillageRumor>();
        }

        return _memoryStore.GetActiveRumors(settlement, currentInGameDay, limit);
    }

    private void LogSafe(string message)
    {
        try
        {
            _logInfo?.Invoke(message);
        }
        catch
        {
            // Never allow logger callbacks to interrupt rumor operations.
        }
    }
}
