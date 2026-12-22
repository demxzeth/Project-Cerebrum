using System.Collections.Concurrent;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Memory;
using Cerebrum.Core.Prompts;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Cerebrum.Mod;

/// <summary>
/// Bridges <see cref="DailyChatterGenerator"/> (10 lines cached once per in-game day)
/// with <c>UI_ChatterText</c> widgets in the world.
/// </summary>
public sealed class AmbientChatterBridge : IDisposable
{
    private const int DisposeWaitTimeoutMs = 1500;

    private static readonly string[] ChatterTextChildCandidates =
        [UeCompatibility.PropTxtChatter, UeCompatibility.PropTextBlock, "Txt_Chatter", "ChatterText", "TextBlock_0", "Text"];

    private readonly CerebrumConfig _config;
    private readonly DailyChatterGenerator _generator;
    private readonly RumorService _rumorService;
    private readonly ILogger _logger;
    private readonly Func<CerebrumConfig> _configSnapshotProvider;
    private readonly Func<CancellationToken> _sessionTokenProvider;
    private readonly ConcurrentDictionary<long, Task> _backgroundTasks = new();
    private readonly ConcurrentQueue<string> _priorityQueue = new();
    private nint _lastChatterWidgetPtr;
    private long _nextTaskId;
    private volatile bool _disposed;

    public AmbientChatterBridge(
        CerebrumConfig config,
        DailyChatterGenerator generator,
        RumorService rumorService,
        ILogger logger,
        Func<CerebrumConfig>? configSnapshotProvider = null,
        Func<CancellationToken>? sessionTokenProvider = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _generator = generator ?? throw new ArgumentNullException(nameof(generator));
        _rumorService = rumorService ?? throw new ArgumentNullException(nameof(rumorService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configSnapshotProvider = configSnapshotProvider ?? (() => _config);
        _sessionTokenProvider = sessionTokenProvider ?? (() => CancellationToken.None);
    }

    public void OnDayChanged(WorldContext world)
    {
        if (_disposed || !_configSnapshotProvider().EnableAmbientChatter)
        {
            return;
        }

        TriggerDailyPoolWarmup(world);
    }

    public void EnqueuePriorityChatterLine(string line)
    {
        if (_disposed || string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        while (_priorityQueue.Count >= 16 && _priorityQueue.TryDequeue(out _))
        {
        }

        _priorityQueue.Enqueue(line.Trim());
    }

    public bool TryApplyLineToActiveChatterWidget(string line)
    {
        if (_disposed || string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        nint ptr = Volatile.Read(ref _lastChatterWidgetPtr);
        if (ptr == 0)
        {
            return false;
        }

        try
        {
            var widget = new UObject(ptr);
            if (!widget.IsValid)
            {
                Volatile.Write(ref _lastChatterWidgetPtr, 0);
                return false;
            }

            return ApplyChatterText(widget, line.Trim());
        }
        catch
        {
            Volatile.Write(ref _lastChatterWidgetPtr, 0);
            return false;
        }
    }

    /// <summary>
    /// Called on the UE4 Game Thread when a <c>UI_ChatterText</c> widget constructs.
    /// Priority lines (e.g. group dialogues) take precedence over cached daily chatter.
    /// </summary>
    public void OnChatterWidgetConstructed(UObject chatterWidget, WorldContext world)
    {
        if (_disposed || !chatterWidget.IsValid)
        {
            return;
        }

        Volatile.Write(ref _lastChatterWidgetPtr, chatterWidget.Address);

        try
        {
            if (_priorityQueue.TryDequeue(out string? priorityLine) && !string.IsNullOrWhiteSpace(priorityLine))
            {
                bool applied = ApplyChatterText(chatterWidget, priorityLine);
                _logger.Info(
                    $"[Cerebrum][Chatter] Applied priority chatter line (applied={applied}, widget='{chatterWidget.GetName()}'): \"{priorityLine}\"");
                return;
            }

            if (!_configSnapshotProvider().EnableAmbientChatter)
            {
                return;
            }

            if (_generator.TryDequeueLine(world, out string line))
            {
                bool applied = ApplyChatterText(chatterWidget, line);
                _logger.Info(
                    $"[Cerebrum][Chatter] Applied daily chatter line (applied={applied}, widget='{chatterWidget.GetName()}'): \"{line}\"");
            }
            else if (!_generator.HasAttemptedDay(world))
            {
                TriggerDailyPoolWarmup(world);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Chatter] Error handling UI_ChatterText construct: {ex.Message}");
        }
    }

    private void TriggerDailyPoolWarmup(WorldContext world)
    {
        if (_disposed || _generator.HasAttemptedDay(world))
        {
            return;
        }

        CancellationToken sessionToken = _sessionTokenProvider();
        if (sessionToken.IsCancellationRequested)
        {
            return;
        }

        long taskId = Interlocked.Increment(ref _nextTaskId);
        Task task = Task.Run(async () =>
        {
            try
            {
                if (_disposed || sessionToken.IsCancellationRequested)
                {
                    return;
                }

                double day = GameDayCalculator.ComputeInGameDay(world);
                IReadOnlyList<VillageRumor> rumors = _rumorService.GetRelevantRumors(settlement: null, day, limit: 3);
                int count = await _generator.EnsureDailyPoolAsync(world, rumors, sessionToken).ConfigureAwait(false);
                _logger.Info(
                    $"[Cerebrum][Chatter] Daily chatter pool ready for Year {world.Year}, {world.Season} Day {world.Day}: {count} lines.");
            }
            catch (OperationCanceledException)
            {
                // Expected on save change or mod unload.
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][Chatter] Daily pool generation failed: {ex.Message}");
            }
        }, CancellationToken.None);

        _backgroundTasks[taskId] = task;
        _ = task.ContinueWith(
            _ => _backgroundTasks.TryRemove(taskId, out Task? _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        if (task.IsCompleted)
        {
            _backgroundTasks.TryRemove(taskId, out _);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Task[] pending = _backgroundTasks.Values.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                Task.WhenAll(pending).Wait(DisposeWaitTimeoutMs);
            }
            catch
            {
                // Ignore cancellation or timeout during unload.
            }
        }

        _backgroundTasks.Clear();
    }

    private static bool ApplyChatterText(UObject widget, string line)
    {
        // UI_ChatterText_C is a UUserWidget whose actual TextBlock child is named "txt_Chatter".
        foreach (string childName in ChatterTextChildCandidates)
        {
            UObject? child = widget.GetObjectProperty(childName);
            if (child != null && child.IsValid && child.SetWidgetText(line) == LhStatus.Ok)
            {
                return true;
            }
        }

        return widget.SetWidgetText(line) == LhStatus.Ok;
    }
}
