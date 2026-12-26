using Cerebrum.Core.Audio;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Localization;
using Cerebrum.Core.Memory;
using Cerebrum.Core.Prompts;
using Cerebrum.Mod.Gameplay;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Game;

namespace Cerebrum.Mod;

/// <summary>
/// Orchestrates autonomous multi-NPC group dialogues (2–5 NPCs) near the player without blocking the game thread:
/// all UE4 queries/calls are dispatched through <see cref="IGameThreadDispatcher"/> with timeouts,
/// lines appear in ambient chatter/bubbles with Cyrillic names in Russian locale,
/// and entering &lt;= 8 m shows a one-shot bottom-left toast offering Alt + E to join.
/// </summary>
public sealed class GroupDialogueManager : IDisposable
{
    private const float JoinRadiusMeters = 30.0f;
    private const float DistanceCheckIntervalSeconds = 0.35f;
    private const long IndicatorRefreshMs = 3000;
    private const float IndicatorToastDurationSec = 4.5f;
    private const int DefaultTurnCount = 3;
    private const int DefaultBubbleSeconds = 5;
    private const int GameThreadTimeoutMs = 1500;
    private const string GroupToastKey = "cerebrum_group_dialogue";
    private const int VkMenu = 0x12;
    private const int VkLMenu = 0xA4;
    private const int VkRMenu = 0xA5;

    private readonly LonghouseGameplayHub _hub;
    private readonly ILlmClient _llmClient;
    private readonly IMemoryStore _memoryStore;
    private readonly NpcDossierStore _dossierStore;
    private readonly RumorService _rumorService;
    private readonly IOverlayNotificationService? _overlay;
    private readonly SpatialVoiceService? _spatialVoice;
    private readonly ITtsClient? _ttsClient;
    private readonly GeminiLiveClient _geminiLiveClient = new();
    private readonly IGameThreadDispatcher? _dispatcher;
    private readonly AmbientChatterBridge? _ambientChatterBridge;
    private readonly IHotkeyService? _hotkeys;
    private readonly Func<WorldContext> _worldProvider;
    private readonly Func<CerebrumConfig> _configProvider;
    private readonly Func<bool> _isPlayerInDialogueProvider;
    private readonly Func<bool> _isMemoryHealthyProvider;
    private readonly ILogger _logger;

    private readonly object _sync = new();
    private CancellationTokenSource? _sessionCts;
    private GroupDialogueSession? _activeSession;
    private readonly HashSet<nint> _pausedActors = new();
    private float _intervalAccumulator;
    private float _distanceCheckAccumulator;
    private int _isStarting;
    private int _isCheckingDistance;
    private volatile bool _isPlayerInRange;
    private long _nextIndicatorToastTicks;
    private bool _wasJoinKeyDown;
    private bool _disposed;

    public event Action<GroupDialogueSession>? PlayerJoinedGroup;

    public GroupDialogueManager(
        LonghouseGameplayHub hub,
        ILlmClient llmClient,
        IMemoryStore memoryStore,
        NpcDossierStore dossierStore,
        RumorService rumorService,
        IOverlayNotificationService? overlay,
        SpatialVoiceService? spatialVoice,
        ITtsClient? ttsClient,
        Func<WorldContext> worldProvider,
        Func<CerebrumConfig> configProvider,
        Func<bool> isPlayerInDialogueProvider,
        Func<bool> isMemoryHealthyProvider,
        ILogger logger,
        IGameThreadDispatcher? dispatcher = null,
        AmbientChatterBridge? ambientChatterBridge = null,
        IHotkeyService? hotkeys = null)
    {
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _memoryStore = memoryStore ?? throw new ArgumentNullException(nameof(memoryStore));
        _dossierStore = dossierStore ?? throw new ArgumentNullException(nameof(dossierStore));
        _rumorService = rumorService ?? throw new ArgumentNullException(nameof(rumorService));
        _overlay = overlay;
        _spatialVoice = spatialVoice;
        _ttsClient = ttsClient;
        _dispatcher = dispatcher;
        _ambientChatterBridge = ambientChatterBridge;
        _hotkeys = hotkeys;
        _worldProvider = worldProvider ?? throw new ArgumentNullException(nameof(worldProvider));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _isPlayerInDialogueProvider = isPlayerInDialogueProvider ?? throw new ArgumentNullException(nameof(isPlayerInDialogueProvider));
        _isMemoryHealthyProvider = isMemoryHealthyProvider ?? throw new ArgumentNullException(nameof(isMemoryHealthyProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public GroupDialogueSession? ActiveSession
    {
        get
        {
            lock (_sync)
            {
                return _activeSession;
            }
        }
    }

    /// <summary>
    /// Lightweight tick — never invokes UE4 world queries synchronously on the game thread.
    /// </summary>
    public void OnTick(float deltaSeconds)
    {
        if (_disposed)
        {
            return;
        }

        CerebrumConfig cfg = _configProvider();
        if (!cfg.EnableAutonomousNpcDialogues)
        {
            if (ActiveSession is not null)
            {
                Reset();
            }

            return;
        }

        GroupDialogueSession? current = ActiveSession;
        if (current is not null && current.IsActive)
        {
            UpdateJoinToastAndKey(current, cfg, deltaSeconds);
            return;
        }

        _isPlayerInRange = false;
        _wasJoinKeyDown = false;

        if (_isPlayerInDialogueProvider() || Volatile.Read(ref _isStarting) != 0)
        {
            return;
        }

        _intervalAccumulator += deltaSeconds;
        int intervalSec = Math.Max(15, cfg.AutonomousDialogueIntervalSeconds);
        if (_intervalAccumulator < intervalSec)
        {
            return;
        }

        _intervalAccumulator = 0f;
        if (Interlocked.CompareExchange(ref _isStarting, 1, 0) == 0)
        {
            _ = Task.Run(() => TryStartAutonomousDialogueAsync(cfg));
        }
    }

    public void TriggerSoon(float delaySeconds = 8f)
    {
        if (_disposed)
        {
            return;
        }

        CerebrumConfig cfg = _configProvider();
        int intervalSec = Math.Max(15, cfg.AutonomousDialogueIntervalSeconds);
        float clampedDelay = Math.Clamp(delaySeconds, 1f, intervalSec);
        _intervalAccumulator = Math.Max(0f, intervalSec - clampedDelay);
    }

    public void Reset()
    {
        GroupDialogueSession? toResume;
        nint[] pausedCopy;
        CancellationTokenSource? ctsToCancel;
        lock (_sync)
        {
            toResume = _activeSession;
            _activeSession = null;
            pausedCopy = _pausedActors.ToArray();
            _pausedActors.Clear();
            ctsToCancel = _sessionCts;
            _sessionCts = null;
            _intervalAccumulator = 0f;
            _distanceCheckAccumulator = 0f;
            _wasJoinKeyDown = false;
        }

        _isPlayerInRange = false;
        Interlocked.Exchange(ref _nextIndicatorToastTicks, 0);

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            try
            {
                ctsToCancel.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        if (toResume is not null)
        {
            toResume.IsActive = false;
            toResume.EndedAtUtc = DateTimeOffset.UtcNow;
        }

        if (pausedCopy.Length > 0)
        {
            ResumeActorsAsync(pausedCopy);
        }

        _spatialVoice?.Stop();
        _overlay?.DismissToast(GroupToastKey);
    }

    private void UpdateJoinToastAndKey(GroupDialogueSession session, CerebrumConfig cfg, float deltaSeconds)
    {
        _distanceCheckAccumulator += deltaSeconds;
        if (_distanceCheckAccumulator >= DistanceCheckIntervalSeconds)
        {
            _distanceCheckAccumulator = 0f;
            if (Interlocked.CompareExchange(ref _isCheckingDistance, 1, 0) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        (bool near, string? compassLabel) = await GetPlayerRangeAndCompassAsync(session, JoinRadiusMeters, cfg.Language).ConfigureAwait(false);
                        _isPlayerInRange = near;
                        long nowTicks = Environment.TickCount64;
                        if (!_isPlayerInDialogueProvider() && session.IsActive && nowTicks >= Volatile.Read(ref _nextIndicatorToastTicks))
                        {
                            Interlocked.Exchange(ref _nextIndicatorToastTicks, nowTicks + IndicatorRefreshMs);
                            bool ru = CerebrumStrings.IsRussian(cfg.Language);
                            var localizedNames = session.Participants.Select(p => LocalizedName(p.DisplayName, cfg.Language)).ToList();
                            string names = localizedNames.Count > 3
                                ? (ru
                                    ? $"{string.Join(", ", localizedNames.Take(3))} и ещё {localizedNames.Count - 3}"
                                    : $"{string.Join(", ", localizedNames.Take(3))} +{localizedNames.Count - 3} more")
                                : string.Join(", ", localizedNames);
                            string wherePart = !string.IsNullOrWhiteSpace(compassLabel) ? $" ({compassLabel})" : string.Empty;
                            string joinKeyLabel = FormatJoinKeyLabel(cfg.GroupDialogueJoinKeyVk, cfg.GroupDialogueJoinRequiresAlt);
                            string toastText = ru
                                ? $"Групповой разговор{wherePart}: {names}. {joinKeyLabel} — присоединиться"
                                : $"Group dialogue{wherePart}: {names}. {joinKeyLabel} to join";
                            _overlay?.ShowOrUpdateToast(GroupToastKey, toastText, OverlayToastSeverity.Info, IndicatorToastDurationSec);
                        }
                    }
                    catch
                    {
                        _isPlayerInRange = false;
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _isCheckingDistance, 0);
                    }
                });
            }
        }

        if (_isPlayerInRange && !_isPlayerInDialogueProvider())
        {
            bool isDown = IsJoinKeyPressed(cfg.GroupDialogueJoinKeyVk, cfg.GroupDialogueJoinRequiresAlt);
            if (isDown && !_wasJoinKeyDown)
            {
                _wasJoinKeyDown = true;
                HandlePlayerJoin(session, cfg);
                return;
            }

            _wasJoinKeyDown = isDown;
        }
        else
        {
            _wasJoinKeyDown = false;
        }
    }

    private void HandlePlayerJoin(GroupDialogueSession session, CerebrumConfig cfg)
    {
        session.PlayerJoined = true;
        session.IsActive = false;
        session.EndedAtUtc = DateTimeOffset.UtcNow;

        bool ru = CerebrumStrings.IsRussian(cfg.Language);
        string names = string.Join(", ", session.Participants.Select(p => LocalizedName(p.DisplayName, cfg.Language)));
        _overlay?.DismissToast(GroupToastKey);
        string toast = ru
            ? $"Вы присоединились к беседе ({names})."
            : $"Joined conversation ({names}).";
        _overlay?.ShowToast(toast, OverlayToastSeverity.Info, 5f);
        _logger.Info($"[Cerebrum][GroupDialogue] Player joined session '{session.SessionId}' ({names}).");

        PersistGroupDialogueMemory(session, cfg);
        PlayerJoinedGroup?.Invoke(session);
        Reset();
    }

    private async Task TryStartAutonomousDialogueAsync(CerebrumConfig cfg)
    {
        try
        {
            if (_disposed || _hub.Npc is null || _hub.Player is null)
            {
                return;
            }

            float searchRadius = Math.Clamp(Math.Max(cfg.AutonomousDialogueRadiusMeters, 25f), 8f, 45f);
            int maxParticipants = Math.Clamp(cfg.AutonomousDialogueMaxParticipants, 2, 5);

            int foundCount = 0;
            bool hasPlayer = false;
            var snapshot = await RunOnGameThreadAsync(() =>
            {
                PlayerStateSnapshot? playerSnap = _hub.Player.GetSnapshot();
                if (playerSnap is null)
                {
                    return null;
                }

                hasPlayer = true;
                IReadOnlyList<NpcSnapshot> nearby = _hub.Npc.FindNearbyNpcs(radiusMeters: searchRadius);
                var pool = new List<(NpcSnapshot Snap, bool IsBusy)>();
                foreach (NpcSnapshot snap in nearby)
                {
                    if (snap.ActorPtr == 0 || LonghouseGameplayHub.IsRawUeActorName(snap.DisplayName))
                    {
                        continue;
                    }

                    string npcId = NpcDossierStore.BuildReadableNpcId(snap.PersistentNpcId, snap.DisplayName);
                    if (string.Equals(npcId, "npc_unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (pool.Any(c => c.Snap.ActorPtr == snap.ActorPtr))
                    {
                        continue;
                    }

                    bool isBusy = false;
                    try
                    {
                        isBusy = _hub.NpcAnimation?.IsUsingFurnitureOrWorkstation(snap.ActorPtr) == true;
                    }
                    catch
                    {
                        // Default to not busy if animation query fails.
                    }

                    pool.Add((snap, isBusy));
                }

                foundCount = pool.Count;
                if (pool.Count < 2)
                {
                    return null;
                }

                // Prefer a tight cluster of NPCs within 15 m of each other.
                List<(NpcSnapshot Snap, bool IsBusy)> bestCluster = pool;
                foreach (var anchor in pool)
                {
                    var cluster = pool
                        .Where(c => c.Snap.Location.DistanceMetersTo(anchor.Snap.Location) <= 15f)
                        .OrderBy(c => c.Snap.Location.DistanceMetersTo(anchor.Snap.Location))
                        .Take(maxParticipants)
                        .ToList();
                    if (cluster.Count >= 2 && (bestCluster == pool || cluster.Count > bestCluster.Count))
                    {
                        bestCluster = cluster;
                    }
                }

                return bestCluster.Take(maxParticipants).ToList();
            }).ConfigureAwait(false);

            if (snapshot is null || snapshot.Count < 2 || _disposed)
            {
                if (!_disposed)
                {
                    _logger.Info($"[Cerebrum][GroupDialogue] Skipped: found {foundCount} nearby NPC(s) within {searchRadius:0}m (player={(hasPlayer ? "ok" : "null")}); retrying in 15s.");
                    TriggerSoon(15f);
                }

                return;
            }

            float radius = searchRadius;

            float cx = snapshot.Average(c => c.Snap.Location.X);
            float cy = snapshot.Average(c => c.Snap.Location.Y);
            float cz = snapshot.Average(c => c.Snap.Location.Z);
            var center = new GameVector3(cx, cy, cz);

            var participants = snapshot.Select(c => new GroupDialogueParticipant(
                NpcId: NpcDossierStore.BuildReadableNpcId(c.Snap.PersistentNpcId, c.Snap.DisplayName),
                DisplayName: LocalizedName(c.Snap.DisplayName, cfg.Language),
                Role: string.IsNullOrWhiteSpace(c.Snap.Role) ? "Villager" : c.Snap.Role.Trim(),
                Gender: c.Snap.Gender != NpcGender.Unknown ? c.Snap.Gender.ToString() : null,
                Age: c.Snap.Age > 0 && c.Snap.Age <= 120 ? c.Snap.Age : null,
                ActorPtr: c.Snap.ActorPtr)).ToList();

            var freeActors = snapshot.Where(c => !c.IsBusy).Select(c => c.Snap.ActorPtr).ToArray();

            var session = new GroupDialogueSession
            {
                Participants = participants,
                CenterX = cx,
                CenterY = cy,
                CenterZ = cz,
                RadiusMeters = radius,
                IsActive = true
            };

            CancellationTokenSource cts;
            lock (_sync)
            {
                if (_activeSession is not null || _disposed)
                {
                    return;
                }

                _activeSession = session;
                _pausedActors.Clear();
                cts = new CancellationTokenSource();
                _sessionCts = cts;
            }

            Interlocked.Exchange(ref _nextIndicatorToastTicks, 0);
            _logger.Info($"[Cerebrum][GroupDialogue] Starting session '{session.SessionId}' with {participants.Count} NPCs ({freeActors.Length} free): {string.Join(", ", participants.Select(p => p.DisplayName))}.");

            await RunGroupDialogueAsync(session, freeActors, center, cfg, cts).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][GroupDialogue] Failed to start session: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _isStarting, 0);
        }
    }

    private async Task RunGroupDialogueAsync(
        GroupDialogueSession session,
        nint[] freeActors,
        GameVector3 center,
        CerebrumConfig cfg,
        CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        try
        {
            // Gently move/orient free NPCs one actor per frame via dispatcher (never disturb working NPCs).
            if (_hub.NpcNavigation is not null && freeActors.Length > 0)
            {
                foreach (nint actorPtr in freeActors)
                {
                    if (ct.IsCancellationRequested || !session.IsActive)
                    {
                        break;
                    }

                    bool paused = await RunOnGameThreadAsync(() =>
                    {
                        try
                        {
                            _hub.NpcNavigation.PauseRoutineAi(actorPtr);
                            _hub.NpcNavigation.MoveToLocation(actorPtr, center, acceptanceRadiusMeters: 2.0f, speed: NpcMoveSpeed.Walk);
                            _hub.NpcNavigation.LookAt(actorPtr, center);
                            return true;
                        }
                        catch
                        {
                            return false;
                        }
                    }).ConfigureAwait(false);

                    if (paused)
                    {
                        lock (_sync)
                        {
                            _pausedActors.Add(actorPtr);
                        }
                    }

                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }

            // Cache live world & village summary ONCE per session on the game thread.
            (WorldContext world, string? villageSummary) = await RunOnGameThreadAsync(() =>
            {
                WorldContext w = _hub.BuildLiveWorldContext(_worldProvider());
                string? vs = null;
                try
                {
                    VillageOverviewSnapshot? ov = _hub.Village?.GetPlayerVillageOverview();
                    if (ov is not null && (ov.PopulationCount > 0 || ov.BuildingCount > 0))
                    {
                        string vName = string.IsNullOrWhiteSpace(ov.VillageName)
                            ? (CerebrumStrings.IsRussian(cfg.Language) ? "Деревня игрока" : "Player Village")
                            : ov.VillageName;
                        vs = $"{vName}: pop={ov.PopulationCount}, food={ov.FoodStock:0}/{ov.FoodDemandPerDay:0}, water={ov.WaterStock:0}/{ov.WaterDemandPerDay:0}, wood={ov.WoodStock:0}/{ov.WoodDemandPerDay:0}";
                        if (ov.MissingSummary is { Count: > 0 })
                        {
                            vs += $"; issues: {string.Join(", ", ov.MissingSummary)}";
                        }
                    }
                }
                catch
                {
                    // Optional village context.
                }

                return (w, vs);
            }).ConfigureAwait(false);

            double inGameDay = GameDayCalculator.ComputeInGameDay(world);
            bool ru = CerebrumStrings.IsRussian(cfg.Language);
            string settlement = world.RegionName ?? "Valley";
            IReadOnlyList<VillageRumor> rumors = _isMemoryHealthyProvider()
                ? _rumorService.GetRelevantRumors(settlement, inGameDay, limit: 3)
                : Array.Empty<VillageRumor>();

            string participantList = string.Join(", ", session.Participants.Select(p => $"{p.DisplayName} ({p.Role})"));
            string rumorsBlock = rumors.Count > 0 ? string.Join("; ", rumors.Select(r => r.Summary)) : (ru ? "особых слухов нет" : "no notable rumors");
            string groupPrefix = ru ? "[Групповой разговор]" : "[Group Dialogue]";

            for (int turnIdx = 0; turnIdx < DefaultTurnCount && !ct.IsCancellationRequested && session.IsActive; turnIdx++)
            {
                GroupDialogueParticipant speaker = session.Participants[turnIdx % session.Participants.Count];
                string transcript = session.Turns.Count == 0
                    ? (ru ? "(начало разговора)" : "(start of conversation)")
                    : string.Join("\n", session.Turns.Select(t => $"{t.SpeakerName}: {t.Text}"));

                string weatherText = string.IsNullOrWhiteSpace(world.Weather) ? (ru ? "неизвестно" : "unknown") : world.Weather;
                string langRule = DialoguePromptBuilder.ResolveLanguageInstruction(cfg.Language);
                string sysPrompt = ru
                    ? $"Ты пишешь ОДНУ короткую естественную реплику (1 предложение, до 20 слов) для NPC {speaker.DisplayName} ({speaker.Role}) в групповой беседе жителей Medieval Dynasty.\nУчастники: {participantList}.\nСезон: {world.Season}, год {world.Year}, день {world.Day}. Погода: {weatherText}.\nСлухи: {rumorsBlock}.\nДеревня: {villageSummary ?? "неизвестно"}.\nВАЖНО: Все имена жителей пиши ТОЛЬКО кириллицей (без латиницы). Ответь ТОЛЬКО текстом реплики без имени говорящего и кавычек."
                    : $"Write ONE short natural spoken line (1 sentence, max 20 words) for NPC {speaker.DisplayName} ({speaker.Role}) in a group conversation in Medieval Dynasty.\n{langRule}\nParticipants: {participantList}.\nSeason: {world.Season}, year {world.Year}, day {world.Day}. Weather: {weatherText}.\nRumors: {rumorsBlock}.\nVillage: {villageSummary ?? "unknown"}.\nReply ONLY with the spoken line without speaker name or quotes.";

                bool useGeminiLiveOnly =
                    string.Equals(cfg.GroupDialogueProvider, "GeminiLive", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(cfg.ResolveGeminiLiveApiKey());

                string line;
                byte[]? preSynthesizedWav = null;

                if (useGeminiLiveOnly)
                {
                    string voiceName = GeminiLiveClient.MapVoiceForNpc(
                        speaker.NpcId,
                        speaker.DisplayName,
                        speaker.Gender,
                        speaker.Age,
                        cfg.GeminiLiveVoiceMale,
                        cfg.GeminiLiveVoiceFemale);
                    string promptText = ru
                        ? $"{sysPrompt}\n\nПредыдущие реплики:\n{transcript}"
                        : $"{sysPrompt}\n\nPrevious lines:\n{transcript}";
                    GeminiLiveTurnResult liveRes = await _geminiLiveClient
                        .SendTextTurnAsync(promptText, sysPrompt, voiceName, cfg, ct)
                        .ConfigureAwait(false);
                    if (ct.IsCancellationRequested || !session.IsActive)
                    {
                        break;
                    }

                    line = (liveRes.OutputTranscript ?? string.Empty).Trim().Trim('"', '«', '»');
                    preSynthesizedWav = liveRes.OutputWavBytes;
                }
                else
                {
                    var messages = new List<ChatMessage>(2)
                    {
                        new(ChatRole.System, sysPrompt),
                        new(ChatRole.User, transcript)
                    };

                    LlmCompletionResult result = await _llmClient.CompleteChatAsync(messages, includeTools: false, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || !session.IsActive)
                    {
                        break;
                    }

                    line = (result.Content ?? string.Empty).Trim().Trim('"', '«', '»');
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(session.Topic))
                {
                    session.Topic = line.Length > 60 ? line[..57] + "..." : line;
                }

                var turn = new GroupDialogueTurn(speaker.NpcId, speaker.DisplayName, line, DateTimeOffset.UtcNow);
                session.Turns.Add(turn);

                string chatterLine = $"{groupPrefix} {speaker.DisplayName}: {line}";
                _ambientChatterBridge?.EnqueuePriorityChatterLine(chatterLine);
                await RunOnGameThreadAsync(() =>
                {
                    _ = _ambientChatterBridge?.TryApplyLineToActiveChatterWidget(chatterLine);
                    _hub.WorldSpeechBubble?.ShowBubbleAboveNpc(speaker.ActorPtr, chatterLine, DefaultBubbleSeconds);
                    if (cfg.RouteNotificationsToGameChat && _hub.GameChat?.IsAvailable == true)
                    {
                        _hub.GameChat.SendChatMessage(groupPrefix, $"{speaker.DisplayName}: {line}");
                    }

                    return true;
                }).ConfigureAwait(false);

                _logger.Info($"[Cerebrum][GroupDialogue] {chatterLine}");

                int estimatedWavMs = 0;
                if (preSynthesizedWav is { Length: > 44 } && _spatialVoice is not null && _spatialVoice.IsAvailable)
                {
                    estimatedWavMs = SpatialVoiceService.EstimateWavDurationMs(preSynthesizedWav);
                    _spatialVoice.PlayWavForNpc(
                        speaker.ActorPtr,
                        preSynthesizedWav,
                        fullVolumeRadius: 3f,
                        maxRadius: 25f,
                        externalCt: ct);
                }
                else if (!useGeminiLiveOnly && cfg.GroupDialogueUseVoice && _spatialVoice is not null && _spatialVoice.IsAvailable)
                {
                    bool voiced = false;
                    if (_ttsClient is not null && !string.IsNullOrWhiteSpace(cfg.TtsEndpointUrl))
                    {
                        try
                        {
                            var profile = new NpcProfile(speaker.NpcId, speaker.DisplayName, speaker.Role, Gender: speaker.Gender, Age: speaker.Age, ActorPtr: speaker.ActorPtr);
                            VoiceProfile voice = NpcVoiceMapper.ResolveVoice(profile, cfg);
                            byte[]? wav = await _ttsClient.SynthesizeWavAsync(line, voice, ct).ConfigureAwait(false);
                            if (wav is { Length: >= 44 } && !ct.IsCancellationRequested)
                            {
                                estimatedWavMs = SpatialVoiceService.EstimateWavDurationMs(wav);
                                _spatialVoice.PlayWavForNpc(speaker.ActorPtr, wav, fullVolumeRadius: 3f, maxRadius: 25f, externalCt: ct);
                                voiced = true;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn($"[Cerebrum][GroupDialogue] TTS unavailable for '{speaker.DisplayName}', trying Gemini Live fallback: {ex.Message}");
                        }
                    }

                    if (!voiced && !string.IsNullOrWhiteSpace(cfg.ResolveGeminiLiveApiKey()) && !ct.IsCancellationRequested)
                    {
                        try
                        {
                            string voiceName = GeminiLiveClient.MapVoiceForNpc(
                                speaker.NpcId,
                                speaker.DisplayName,
                                speaker.Gender,
                                speaker.Age,
                                cfg.GeminiLiveVoiceMale,
                                cfg.GeminiLiveVoiceFemale);
                            string ttsInstruction = ru
                                ? $"Озвучь ТОЛЬКО следующую реплику персонажа {speaker.DisplayName} ({speaker.Role}) естественным голосом, без комментариев и добавлений."
                                : $"Speak ONLY the following line as {speaker.DisplayName} ({speaker.Role}) naturally, with no extra commentary.";
                            GeminiLiveTurnResult liveRes = await _geminiLiveClient
                                .SendTextTurnAsync(line, ttsInstruction, voiceName, cfg, ct)
                                .ConfigureAwait(false);
                            if (liveRes.OutputWavBytes is { Length: > 44 } liveWav && !ct.IsCancellationRequested)
                            {
                                estimatedWavMs = SpatialVoiceService.EstimateWavDurationMs(liveWav);
                                _spatialVoice.PlayWavForNpc(
                                    speaker.ActorPtr,
                                    liveWav,
                                    fullVolumeRadius: 3f,
                                    maxRadius: 25f,
                                    externalCt: ct);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn($"[Cerebrum][GroupDialogue] Gemini Live fallback voice failed for '{speaker.DisplayName}': {ex.Message}");
                        }
                    }
                }

                int turnDelayMs = Math.Clamp(Math.Max(DefaultBubbleSeconds * 1000, estimatedWavMs + 600), DefaultBubbleSeconds * 1000, 25_000);
                await Task.Delay(turnDelayMs, ct).ConfigureAwait(false);
            }

            if (session.IsActive && !ct.IsCancellationRequested)
            {
                PersistGroupDialogueMemory(session, cfg);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.Debug($"[Cerebrum][GroupDialogue] Session '{session.SessionId}' cancelled.");
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][GroupDialogue] Session '{session.SessionId}' failed: {ex.Message}");
        }
        finally
        {
            session.IsActive = false;
            session.EndedAtUtc ??= DateTimeOffset.UtcNow;

            nint[] toResume;
            lock (_sync)
            {
                toResume = _pausedActors.ToArray();
                _pausedActors.Clear();
                if (ReferenceEquals(_activeSession, session))
                {
                    _activeSession = null;
                    _sessionCts = null;
                }
            }

            _isPlayerInRange = false;
            Interlocked.Exchange(ref _nextIndicatorToastTicks, 0);
            _overlay?.DismissToast(GroupToastKey);

            if (toResume.Length > 0)
            {
                ResumeActorsAsync(toResume);
            }

            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }
    }

    private void PersistGroupDialogueMemory(GroupDialogueSession session, CerebrumConfig cfg)
    {
        if (!_isMemoryHealthyProvider() || session.Turns.Count == 0)
        {
            return;
        }

        try
        {
            WorldContext world = _worldProvider();
            double inGameDay = GameDayCalculator.ComputeInGameDay(world);
            string settlement = world.RegionName ?? "Valley";
            bool ru = CerebrumStrings.IsRussian(cfg.Language);

            string names = string.Join(", ", session.Participants.Select(p => p.DisplayName));
            string transcript = string.Join(" | ", session.Turns.Select(t => $"{t.SpeakerName}: {t.Text}"));
            string summary = ru
                ? $"Разговор с {names}: {transcript}"
                : $"Conversation with {names}: {transcript}";
            if (summary.Length > 400)
            {
                summary = summary[..397] + "...";
            }

            foreach (GroupDialogueParticipant participant in session.Participants)
            {
                try
                {
                    foreach (GroupDialogueTurn turn in session.Turns)
                    {
                        string speakerType = string.Equals(turn.SpeakerNpcId, participant.NpcId, StringComparison.OrdinalIgnoreCase)
                            ? "Npc"
                            : "Player";
                        string text = speakerType == "Npc" ? turn.Text : $"[{turn.SpeakerName}] {turn.Text}";
                        _memoryStore.AppendTurn(participant.NpcId, speakerType, text, inGameDay, settlement);
                    }

                    _memoryStore.AddMemoryFact(
                        participant.NpcId,
                        $"group_{session.SessionId[..Math.Min(8, session.SessionId.Length)]}",
                        summary,
                        importance: 5,
                        recordedDay: inGameDay);
                }
                catch (Exception ex)
                {
                    _logger.Warn($"[Cerebrum][GroupDialogue] Failed saving memory for '{participant.NpcId}': {ex.Message}");
                }
            }

            // Update inter-NPC relationships based on conversation tone.
            if (_dossierStore.IsInitialized && session.Participants.Count >= 2)
            {
                (int relDelta, string toneReason) = InferConversationToneDelta(transcript);
                for (int i = 0; i < session.Participants.Count; i++)
                {
                    for (int j = i + 1; j < session.Participants.Count; j++)
                    {
                        GroupDialogueParticipant a = session.Participants[i];
                        GroupDialogueParticipant b = session.Participants[j];
                        try
                        {
                            _dossierStore.AdjustNpcRelationship(a.NpcId, b.NpcId, b.DisplayName, relDelta, toneReason, inGameDay);
                            _dossierStore.AdjustNpcRelationship(b.NpcId, a.NpcId, a.DisplayName, relDelta, toneReason, inGameDay);
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn($"[Cerebrum][GroupDialogue] Failed updating relationship {a.NpcId}<->{b.NpcId}: {ex.Message}");
                        }
                    }
                }
            }

            _logger.Info($"[Cerebrum][GroupDialogue] Persisted {session.Turns.Count} turn(s) and summary for {session.Participants.Count} participant(s).");
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][GroupDialogue] PersistGroupDialogueMemory failed: {ex.Message}");
        }
    }

    private static (int Delta, string Reason) InferConversationToneDelta(string transcript)
    {
        string lower = (transcript ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("дурак") || lower.Contains("злю") || lower.Contains("ненави") || lower.Contains("спор") ||
            lower.Contains("ссор") || lower.Contains("лгун") || lower.Contains("fool") || lower.Contains("angry") ||
            lower.Contains("argue") || lower.Contains("liar") || lower.Contains("hate") || lower.Contains("quarrel"))
        {
            return (-6, "group_quarrel");
        }

        if (lower.Contains("слышал") || lower.Contains("говорят") || lower.Contains("слух") || lower.Contains("новост") ||
            lower.Contains("heard") || lower.Contains("rumor") || lower.Contains("gossip") || lower.Contains("news"))
        {
            return (2, "group_rumors");
        }

        return (4, "group_friendly_chat");
    }

    private async Task<(bool Near, string? CompassLabel)> GetPlayerRangeAndCompassAsync(
        GroupDialogueSession session,
        float maxMeters,
        string? language)
    {
        if (_hub.Player is null)
        {
            return (false, null);
        }

        bool ru = CerebrumStrings.IsRussian(language);
        return await RunOnGameThreadAsync(() =>
        {
            PlayerStateSnapshot? player = _hub.Player.GetSnapshot();
            if (player is null)
            {
                return (false, (string?)null);
            }

            var center = new GameVector3(session.CenterX, session.CenterY, session.CenterZ);
            bool near = player.Location.DistanceMetersTo(center) <= maxMeters;
            float yaw = 0f;
            try
            {
                Longhouse.UE5.UObject? playerObj = _hub.Player.GetPlayerCharacter();
                Longhouse.UE5.UFunction? fn = playerObj?.GetClass()?.FindFunction("K2_GetActorRotation");
                if (playerObj is not null && playerObj.IsValid && fn is not null && fn.IsValid)
                {
                    using var call = Longhouse.UE5.UFunctionCall.Create(playerObj, fn);
                    if (call.IsValid && call.TryInvoke() && call.TryGetResult<GroupUeRotator>(out var rot, "ReturnValue") && float.IsFinite(rot.Yaw))
                    {
                        yaw = rot.Yaw;
                    }
                }
            }
            catch
            {
                // Default yaw = 0.
            }

            string compass = SpatialVoiceAttenuation.FormatCompassAndDistance(
                player.Location.X,
                player.Location.Y,
                yaw,
                session.CenterX,
                session.CenterY,
                ru);
            return (near, (string?)compass);
        }).ConfigureAwait(false);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct GroupUeRotator
    {
        public float Pitch;
        public float Yaw;
        public float Roll;
    }

    private void ResumeActorsAsync(nint[] actorPtrs)
    {
        if (_hub.NpcNavigation is null || actorPtrs.Length == 0)
        {
            return;
        }

        if (_dispatcher is not null)
        {
            _dispatcher.Enqueue(() =>
            {
                foreach (nint actorPtr in actorPtrs)
                {
                    if (actorPtr == 0) continue;
                    try
                    {
                        _hub.NpcNavigation.ResumeRoutineAi(actorPtr);
                    }
                    catch
                    {
                        // Ignore resume errors during shutdown/save switch.
                    }
                }
            });
            return;
        }

        foreach (nint actorPtr in actorPtrs)
        {
            if (actorPtr == 0) continue;
            try
            {
                _hub.NpcNavigation.ResumeRoutineAi(actorPtr);
            }
            catch
            {
                // Ignore resume errors during shutdown/save switch.
            }
        }
    }

    private async Task<T?> RunOnGameThreadAsync<T>(Func<T> func)
    {
        if (_dispatcher is null)
        {
            return func();
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher.Enqueue(() =>
        {
            if (_disposed)
            {
                tcs.TrySetCanceled();
                return;
            }

            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        Task completed = await Task.WhenAny(tcs.Task, Task.Delay(GameThreadTimeoutMs)).ConfigureAwait(false);
        if (ReferenceEquals(completed, tcs.Task))
        {
            return await tcs.Task.ConfigureAwait(false);
        }

        return default;
    }

    private static string LocalizedName(string rawName, string? language)
        => NpcNameTransliterator.ToCyrillicIfRussian(rawName, language);

    private static string FormatJoinKeyLabel(int vk, bool requiresAlt)
    {
        string key = vk switch
        {
            0xBB => "+",
            0x6B => "Num+",
            >= 0x41 and <= 0x5A => ((char)vk).ToString(),
            >= 0x30 and <= 0x39 => ((char)vk).ToString(),
            _ => $"0x{vk:X}"
        };
        return requiresAlt ? $"Alt + {key}" : key;
    }

    private bool IsJoinKeyPressed(int primaryVk, bool requiresAlt)
    {
        if (_hotkeys is null)
        {
            return false;
        }

        if (!requiresAlt)
        {
            return _hotkeys.IsKeyDown(primaryVk);
        }

        bool altDown = _hotkeys.IsKeyDown(VkMenu) || _hotkeys.IsKeyDown(VkLMenu) || _hotkeys.IsKeyDown(VkRMenu);
        return altDown && _hotkeys.IsKeyDown(primaryVk);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Reset();
    }
}
