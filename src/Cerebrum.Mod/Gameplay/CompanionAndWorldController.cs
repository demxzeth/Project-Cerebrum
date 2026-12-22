using System.Diagnostics;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Gameplay;
using Cerebrum.Core.Localization;
using Cerebrum.Core.Memory;
using Cerebrum.Core.Prompts;
using Longhouse.Core;
using Longhouse.Game;

namespace Cerebrum.Mod.Gameplay;

public enum CompanionFollowMode
{
    None = 0,
    Follow = 1,
    Hunt = 2,
    Guard = 3
}

/// <summary>
/// Manages real-time Longhouse.Game world behaviors on the UE4 Game Thread:
/// companion following (#3), hunting/defense (#4), guiding (#6), gift memories (#18),
/// crime rumors (#19), and proactive hails (#20).
/// </summary>
public sealed class CompanionAndWorldController : IDisposable
{
    private const float CompanionTickSeconds = 2.0f;
    private const float StrikeCooldownSeconds = 3.5f;
    private const float HailTickSeconds = 10.0f;
    private const float BanterTickSeconds = 60.0f;

    private readonly LonghouseGameplayHub _hub;
    private readonly IMemoryStore _memoryStore;
    private readonly RumorService _rumorService;
    private readonly DailyChatterGenerator _chatterGenerator;
    private readonly CampaignLedger _ledger;
    private readonly Func<WorldContext> _worldProvider;
    private readonly Func<CerebrumConfig> _configProvider;
    private readonly Func<bool> _isDialogueOpenProvider;
    private readonly ILogger _logger;

    private readonly object _sync = new();
    private float _companionAccumSeconds;
    private float _hailAccumSeconds;
    private float _banterAccumSeconds;
    private long _lastStrikeTicks;

    private nint _companionActorPtr;
    private string _companionNpcId = string.Empty;
    private string _companionName = string.Empty;
    private CompanionFollowMode _companionMode = CompanionFollowMode.None;

    private nint _guideActorPtr;
    private string _guideTargetName = string.Empty;
    private GameVector3 _guideDestination;
    private bool _isGuiding;
    private bool _guideTargetIsBuilding;
    private bool _guidePausedForPlayer;
    private GameVector3 _guideLastPos;
    private float _guideStallSeconds;

    private bool _disposed;

    public CompanionAndWorldController(
        LonghouseGameplayHub hub,
        IMemoryStore memoryStore,
        RumorService rumorService,
        DailyChatterGenerator chatterGenerator,
        CampaignLedger ledger,
        Func<WorldContext> worldProvider,
        Func<CerebrumConfig> configProvider,
        Func<bool> isDialogueOpenProvider,
        ILogger logger)
    {
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _memoryStore = memoryStore ?? throw new ArgumentNullException(nameof(memoryStore));
        _rumorService = rumorService ?? throw new ArgumentNullException(nameof(rumorService));
        _chatterGenerator = chatterGenerator ?? throw new ArgumentNullException(nameof(chatterGenerator));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _worldProvider = worldProvider ?? throw new ArgumentNullException(nameof(worldProvider));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _isDialogueOpenProvider = isDialogueOpenProvider ?? throw new ArgumentNullException(nameof(isDialogueOpenProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        if (_hub.Player is not null)
        {
            _hub.Player.PlayerDamaged += OnPlayerDamaged;
        }

        if (_hub.Npc is not null)
        {
            _hub.Npc.GiftGivenToNpc += OnGiftGivenToNpc;
        }

        if (_hub.NpcCombatSupport is not null)
        {
            _hub.NpcCombatSupport.HostileKilledNearby += OnHostileKilledNearby;
        }

        if (_hub.Crime is not null)
        {
            _hub.Crime.CrimeCommitted += OnCrimeCommitted;
        }
    }

    public bool StartCompanion(nint actorPtr, string npcId, string displayName, CompanionFollowMode mode)
    {
        if (_disposed || actorPtr == 0 || mode == CompanionFollowMode.None)
        {
            return false;
        }

        nint oldCompanionPtr;
        nint oldGuidePtr;
        lock (_sync)
        {
            oldCompanionPtr = _companionActorPtr;
            oldGuidePtr = _isGuiding ? _guideActorPtr : 0;

            _isGuiding = false;
            _guideActorPtr = 0;
            _companionActorPtr = actorPtr;
            _companionNpcId = npcId;
            _companionName = displayName;
            _companionMode = mode;
        }

        if (oldCompanionPtr != 0 && oldCompanionPtr != actorPtr)
        {
            _hub.NpcNavigation?.StopMovement(oldCompanionPtr);
            _hub.NpcNavigation?.ResumeRoutineAi(oldCompanionPtr);
        }

        if (oldGuidePtr != 0 && oldGuidePtr != actorPtr)
        {
            _hub.NpcNavigation?.StopMovement(oldGuidePtr);
            _hub.NpcNavigation?.ResumeRoutineAi(oldGuidePtr);
        }

        _hub.NpcNavigation?.PauseRoutineAi(actorPtr);
        nint playerPtr = _hub.Player?.GetPlayerCharacter()?.Address ?? 0;
        if (playerPtr != 0)
        {
            _hub.NpcNavigation?.FollowActor(actorPtr, playerPtr, acceptanceRadiusMeters: 2.5f, speed: NpcMoveSpeed.Jog);
        }

        _logger.Info($"[Cerebrum][Companion] '{displayName}' (0x{actorPtr:X}) started mode={mode}.");
        return true;
    }

    public void StopAllActors()
    {
        nint companionPtr;
        nint guidePtr;
        lock (_sync)
        {
            companionPtr = _companionActorPtr;
            guidePtr = _isGuiding ? _guideActorPtr : 0;
            _companionActorPtr = 0;
            _companionNpcId = string.Empty;
            _companionName = string.Empty;
            _companionMode = CompanionFollowMode.None;
            _isGuiding = false;
            _guideActorPtr = 0;
        }

        if (companionPtr != 0)
        {
            _hub.NpcNavigation?.StopMovement(companionPtr);
            _hub.NpcNavigation?.ResumeRoutineAi(companionPtr);
        }

        if (guidePtr != 0 && guidePtr != companionPtr)
        {
            _hub.NpcNavigation?.StopMovement(guidePtr);
            _hub.NpcNavigation?.ResumeRoutineAi(guidePtr);
        }
    }

    public bool StartGuiding(nint npcActorPtr, string npcName, string targetQuery, out GameVector3 resolvedDestination)
    {
        resolvedDestination = GameVector3.Zero;
        if (_disposed || npcActorPtr == 0 || string.IsNullOrWhiteSpace(targetQuery))
        {
            return false;
        }

        GameVector3? dest = _hub.NpcNavigation?.ResolveLandmarkOrBuilding(targetQuery.Trim());
        bool isBuilding = dest is not null;
        if (dest is null && _hub.Npc is not null)
        {
            foreach (NpcSnapshot npc in _hub.Npc.FindNearbyNpcs(radiusMeters: 250f))
            {
                if (npc.ActorPtr != 0 &&
                    (npc.DisplayName.Contains(targetQuery, StringComparison.OrdinalIgnoreCase) ||
                     npc.Role.Contains(targetQuery, StringComparison.OrdinalIgnoreCase)))
                {
                    dest = npc.Location;
                    break;
                }
            }
        }

        if (dest is null)
        {
            return false;
        }

        resolvedDestination = dest.Value;

        lock (_sync)
        {
            _companionActorPtr = 0;
            _companionMode = CompanionFollowMode.None;
            _guideActorPtr = npcActorPtr;
            _guideTargetName = targetQuery.Trim();
            _guideDestination = resolvedDestination;
            _isGuiding = true;
            _guideTargetIsBuilding = isBuilding;
            _guidePausedForPlayer = false;
            _guideLastPos = GameVector3.Zero;
            _guideStallSeconds = 0f;
        }

        _hub.NpcNavigation?.PauseRoutineAi(npcActorPtr);
        _hub.NpcNavigation?.MoveToLocation(npcActorPtr, resolvedDestination, acceptanceRadiusMeters: 2.0f, speed: NpcMoveSpeed.Walk);
        _logger.Info($"[Cerebrum][Guide] '{npcName}' guiding player to '{targetQuery}' ({resolvedDestination.X:0},{resolvedDestination.Y:0},{resolvedDestination.Z:0}).");
        return true;
    }

    public void OnTick(float deltaSeconds)
    {
        if (_disposed)
        {
            return;
        }

        CerebrumConfig cfg = _configProvider();

        _companionAccumSeconds += deltaSeconds;
        if (_companionAccumSeconds >= CompanionTickSeconds)
        {
            _companionAccumSeconds = 0f;
            if (cfg.EnableCompanionAndMovementActions)
            {
                TickCompanionAndGuide();
            }
        }

        _hailAccumSeconds += deltaSeconds;
        if (_hailAccumSeconds >= HailTickSeconds)
        {
            _hailAccumSeconds = 0f;
            if (cfg.EnableSocialAndProactiveEvents && !_isDialogueOpenProvider())
            {
                TickProactiveHails(cfg);
            }
        }

        _banterAccumSeconds += deltaSeconds;
        if (_banterAccumSeconds >= BanterTickSeconds)
        {
            _banterAccumSeconds = 0f;
            if (cfg.EnableSocialAndProactiveEvents && !_isDialogueOpenProvider())
            {
                TickAmbientNpcBanter(cfg);
            }
        }
    }

    private void TickCompanionAndGuide()
    {
        nint companionPtr;
        CompanionFollowMode mode;
        nint guidePtr;
        bool isGuiding;
        GameVector3 guideDest;
        string guideName;
        bool wasPaused;

        lock (_sync)
        {
            companionPtr = _companionActorPtr;
            mode = _companionMode;
            guidePtr = _guideActorPtr;
            isGuiding = _isGuiding;
            guideDest = _guideDestination;
            guideName = _guideTargetName;
            wasPaused = _guidePausedForPlayer;
        }

        if ((companionPtr == 0 || mode == CompanionFollowMode.None) && (!isGuiding || guidePtr == 0))
        {
            return;
        }

        PlayerStateSnapshot? playerSnap = _hub.Player?.GetSnapshot();
        if (playerSnap is null)
        {
            return;
        }

        if (companionPtr != 0 && mode != CompanionFollowMode.None && _hub.NpcNavigation is not null)
        {
            GameVector3? compLocation = _hub.Npc?.GetActorLocation(companionPtr);
            if (!compLocation.HasValue)
            {
                StopAllActors();
                return;
            }

            bool engagedHostile = false;
            if ((mode == CompanionFollowMode.Hunt || mode == CompanionFollowMode.Guard) && _hub.NpcCombatSupport is not null)
            {
                IReadOnlyList<HostileTargetInfo> hostiles = _hub.NpcCombatSupport.FindHostilesInRadius(playerSnap.Location, radiusMeters: 25f);
                HostileTargetInfo? target = hostiles.FirstOrDefault(h => h.IsAlive);
                if (target is not null)
                {
                    engagedHostile = true;
                    EngageHostile(companionPtr, target);
                }
            }

            if (!engagedHostile)
            {
                float distMeters = compLocation.Value.DistanceMetersTo(playerSnap.Location);
                if (distMeters > 3.5f)
                {
                    NpcMoveSpeed speed = distMeters > 10f ? NpcMoveSpeed.Sprint : NpcMoveSpeed.Jog;
                    _hub.NpcNavigation.FollowActor(companionPtr, playerSnap.ActorPtr, acceptanceRadiusMeters: 2.5f, speed: speed);
                }
            }
        }

        if (isGuiding && guidePtr != 0 && _hub.NpcNavigation is not null)
        {
            GameVector3? guideLocation = _hub.Npc?.GetActorLocation(guidePtr);
            if (!guideLocation.HasValue)
            {
                lock (_sync)
                {
                    _isGuiding = false;
                    _guideActorPtr = 0;
                }

                return;
            }

            float distToGoal = guideLocation.Value.DistanceMetersTo(guideDest);
            bool targetIsBuilding;
            float stallSeconds;
            lock (_sync)
            {
                targetIsBuilding = _guideTargetIsBuilding;
                float moved = _guideLastPos.DistanceMetersTo(guideLocation.Value);
                if (distToGoal <= 8.5f && moved < 0.4f && !wasPaused)
                {
                    _guideStallSeconds += CompanionTickSeconds;
                }
                else
                {
                    _guideStallSeconds = 0f;
                }

                _guideLastPos = guideLocation.Value;
                stallSeconds = _guideStallSeconds;
            }

            float arrivalRadius = targetIsBuilding ? 6.5f : 3.5f;
            if (distToGoal <= arrivalRadius || (distToGoal <= 8.5f && stallSeconds >= 4.0f))
            {
                lock (_sync)
                {
                    _isGuiding = false;
                    _guideActorPtr = 0;
                    _guideStallSeconds = 0f;
                }

                _hub.NpcNavigation.StopMovement(guidePtr);
                _hub.NpcNavigation.LookAt(guidePtr, playerSnap.Location);
                _hub.NpcNavigation.ResumeRoutineAi(guidePtr);
                string arrivedMsg = CerebrumStrings.IsRussian(_configProvider().Language)
                    ? "Мы на месте."
                    : "Here we are.";
                _hub.WorldSpeechBubble?.ShowBubbleAboveNpc(guidePtr, arrivedMsg, 4.0f);
                _logger.Info($"[Cerebrum][Guide] '{guideName}' reached destination (dist={distToGoal:0.1}m, stall={stallSeconds:0.1}s).");
                return;
            }

            float distToPlayer = guideLocation.Value.DistanceMetersTo(playerSnap.Location);
            if (distToPlayer > 15.0f)
            {
                if (!wasPaused)
                {
                    lock (_sync)
                    {
                        _guidePausedForPlayer = true;
                    }

                    _hub.NpcNavigation.StopMovement(guidePtr);
                    _hub.NpcNavigation.LookAt(guidePtr, playerSnap.Location);
                }
            }
            else if (wasPaused)
            {
                lock (_sync)
                {
                    _guidePausedForPlayer = false;
                }

                _hub.NpcNavigation.MoveToLocation(guidePtr, guideDest, acceptanceRadiusMeters: 2.0f, speed: NpcMoveSpeed.Walk);
            }
        }
    }

    private void EngageHostile(nint companionPtr, HostileTargetInfo target)
    {
        if (_hub.NpcCombatSupport is null)
        {
            return;
        }

        _hub.NpcNavigation?.FollowActor(companionPtr, target.ActorPtr, acceptanceRadiusMeters: 2.0f, speed: NpcMoveSpeed.Sprint);
        _hub.NpcNavigation?.LookAt(companionPtr, target.Location);
        _ = _hub.NpcCombatSupport.TryCommandNativeAttack(companionPtr, target.ActorPtr);

        long nowTicks = Stopwatch.GetTimestamp();
        double elapsedSec = (nowTicks - _lastStrikeTicks) / (double)Stopwatch.Frequency;
        if (elapsedSec >= StrikeCooldownSeconds)
        {
            _lastStrikeTicks = nowTicks;
            _hub.NpcAnimation?.PlayEmote(companionPtr, NpcEmoteKind.Point);
            _hub.NpcCombatSupport.ApplyCompanionStrike(companionPtr, target.ActorPtr, baseDamage: 22f);
        }
    }

    private void TickProactiveHails(CerebrumConfig cfg)
    {
        if (_hub.Npc is null || _hub.Player is null)
        {
            return;
        }

        WorldContext world = _worldProvider();
        double day = GameDayCalculator.ComputeInGameDay(world);
        if (!_ledger.HasAnyPotentialHailCandidate(day))
        {
            return;
        }

        int dayInt = (int)Math.Floor(day);
        bool isRu = CerebrumStrings.IsRussian(cfg.Language);

        IReadOnlyList<NpcSnapshot> nearby = _hub.Npc.FindNearbyNpcs(radiusMeters: 4.5f);
        if (nearby.Count == 0)
        {
            return;
        }

        PlayerStateSnapshot? player = _hub.Player.GetSnapshot();
        if (player is null)
        {
            return;
        }

        foreach (NpcSnapshot npc in nearby)
        {
            string npcId = NpcDossierStore.BuildReadableNpcId(npc.PersistentNpcId, npc.DisplayName);
            NpcInteractionMeta meta = _ledger.GetNpcMeta(npcId);
            if ((int)Math.Floor(meta.LastHailDay) >= dayInt)
            {
                continue;
            }

            string? hailBubble = null;
            string? topic = null;

            LoanRecord? loan = _ledger.GetActiveLoanForNpc(npcId);
            if (loan is not null && loan.IsOverdue)
            {
                hailBubble = isRu ? "Эй, путник! Время отдавать долг!" : "Hey traveler! It's time to repay your debt!";
                topic = $"Overdue debt of {loan.AmountDue} coins owed to {npc.DisplayName}";
            }
            else if (_ledger.GetActiveFavorForNpc(npcId) is { } favor && (favor.DeadlineDay - day) <= 0.5)
            {
                hailBubble = isRu ? "Погоди! Что там с моим поручением?" : "Hold on! How goes that favor I asked?";
                topic = $"Favor deadline approaching for {favor.ItemDisplayName} x{favor.RequiredCount}";
            }
            else if (npc.IsPlayerVillager && meta.LastSpokenDay > 0 && (day - meta.LastSpokenDay) >= 5.0)
            {
                hailBubble = isRu ? "Минутку, староста — есть разговор по деревне." : "A moment, castellan — we need to talk about the village.";
                topic = "Long time since last check-in with villager";
            }

            if (hailBubble is not null && topic is not null)
            {
                _ledger.RecordHail(npcId, day, topic);
                _hub.NpcNavigation?.LookAt(npc.ActorPtr, player.Location);
                _hub.WorldSpeechBubble?.ShowBubbleAboveNpc(npc.ActorPtr, hailBubble, 4.5f);
                _logger.Info($"[Cerebrum][Hail] '{npc.DisplayName}' prepared hail: {topic}");
                break;
            }
        }
    }

    private void TickAmbientNpcBanter(CerebrumConfig cfg)
    {
        if (_hub.Npc is null || _hub.WorldSpeechBubble is null)
        {
            return;
        }

        try
        {
            IReadOnlyList<NpcSnapshot> nearby = _hub.Npc.FindNearbyNpcs(radiusMeters: 4.0f);
            var named = nearby
                .Where(n => n.ActorPtr != 0 && !LonghouseGameplayHub.IsRawUeActorName(n.DisplayName))
                .Take(2)
                .ToArray();

            if (named.Length < 2)
            {
                return;
            }

            NpcSnapshot speaker = named[0];
            NpcSnapshot listener = named[1];

            WorldContext world = _worldProvider();
            string line;
            if (_chatterGenerator.TryDequeueLine(world, out string cachedLine) &&
                !string.IsNullOrWhiteSpace(cachedLine))
            {
                line = cachedLine;
            }
            else
            {
                bool isRu = CerebrumStrings.IsRussian(cfg.Language);
                line = isRu
                    ? $"Как дела сегодня, {listener.DisplayName}?"
                    : $"How goes the day, {listener.DisplayName}?";
            }

            if (_hub.WorldSpeechBubble.ShowBubbleAboveNpc(speaker.ActorPtr, line, 4.0f))
            {
                _logger.Debug($"[Cerebrum][Banter] {speaker.DisplayName} -> {listener.DisplayName}: {line}");
            }
        }
        catch
        {
            // Ignore transient world query issues.
        }
    }

    private void OnPlayerDamaged(PlayerDamagedEvent evt)
    {
        nint companionPtr;
        CompanionFollowMode mode;
        lock (_sync)
        {
            companionPtr = _companionActorPtr;
            mode = _companionMode;
        }

        if (companionPtr == 0 || mode == CompanionFollowMode.None || _hub.NpcCombatSupport is null)
        {
            return;
        }

        if (evt.InstigatorActorPtr != 0 && evt.InstigatorActorPtr != evt.PlayerActorPtr)
        {
            _hub.NpcNavigation?.FollowActor(companionPtr, evt.InstigatorActorPtr, 2.0f, NpcMoveSpeed.Sprint);
            _ = _hub.NpcCombatSupport.TryCommandNativeAttack(companionPtr, evt.InstigatorActorPtr);
        }
    }

    private void OnGiftGivenToNpc(GiftGivenToNpcEvent evt)
    {
        if (!_configProvider().EnableSocialAndProactiveEvents || string.IsNullOrWhiteSpace(evt.PersistentNpcId))
        {
            return;
        }

        try
        {
            WorldContext world = _worldProvider();
            double day = GameDayCalculator.ComputeInGameDay(world);
            string lang = _configProvider().Language;
            string desc = CerebrumStrings.IsRussian(lang)
                ? $"Игрок подарил предмет '{evt.ItemRowName}' x{evt.Quantity} ({world.Season}, год {world.Year})."
                : $"The player gifted '{evt.ItemRowName}' x{evt.Quantity} ({world.Season}, year {world.Year}).";

            _memoryStore.AddMemoryFact(
                evt.PersistentNpcId,
                $"gift_{evt.ItemRowName}_{world.Year}_{world.Season}_{world.Day}",
                desc,
                importance: 8,
                recordedDay: day);
            _logger.Info($"[Cerebrum][Social] Recorded gift memory for '{evt.PersistentNpcId}': {evt.ItemRowName} x{evt.Quantity}.");
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Social] Failed to record gift memory: {ex.Message}");
        }
    }

    private void OnHostileKilledNearby(HostileKilledNearbyEvent evt)
    {
        nint companionPtr;
        string companionId;
        lock (_sync)
        {
            companionPtr = _companionActorPtr;
            companionId = _companionNpcId;
        }

        if (companionPtr == 0 || string.IsNullOrWhiteSpace(companionId))
        {
            return;
        }

        try
        {
            double day = GameDayCalculator.ComputeInGameDay(_worldProvider());
            bool isRu = CerebrumStrings.IsRussian(_configProvider().Language);
            string desc = isRu
                ? $"Вместе с игроком сражались против '{evt.HostileName}' и победили."
                : $"Fought alongside the player and defeated '{evt.HostileName}'.";

            _memoryStore.AddMemoryFact(
                companionId,
                $"hunt_{evt.HostileName}_{(int)Math.Floor(day)}",
                desc,
                importance: 7,
                recordedDay: day);
            _hub.NpcAnimation?.PlayEmote(companionPtr, NpcEmoteKind.Cheer);
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Companion] Failed to record combat memory: {ex.Message}");
        }
    }

    private void OnCrimeCommitted(CrimeEvent evt)
    {
        if (!_configProvider().EnableSocialAndProactiveEvents)
        {
            return;
        }

        try
        {
            WorldContext world = _worldProvider();
            double day = GameDayCalculator.ComputeInGameDay(world);
            bool isRu = CerebrumStrings.IsRussian(_configProvider().Language);
            string rumorText = isRu
                ? $"По поселению разлетелся слух о проступке путника ({evt.CrimeType}, штраф: {evt.FineCoins} монет)."
                : $"Word spread quickly of a crime committed by the traveler ({evt.CrimeType}, fine: {evt.FineCoins} coins).";

            _rumorService.RecordRumor(
                settlement: "Valley",
                sourceNpcId: "witness_crime",
                summary: rumorText,
                importance: 8,
                currentInGameDay: day,
                decayDays: 7,
                isGlobal: true);

            _chatterGenerator.Reset();

            if (evt.WitnessActorPtr != 0 && _hub.Npc is not null)
            {
                NpcSnapshot? witness = _hub.Npc.GetFromActor(evt.WitnessActorPtr);
                if (witness is not null)
                {
                    _hub.Npc.SetMood(evt.WitnessActorPtr, Math.Clamp(witness.Mood - 20, -100, 100));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Crime] Failed to process crime event: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hub.Player is not null)
        {
            _hub.Player.PlayerDamaged -= OnPlayerDamaged;
        }

        if (_hub.Npc is not null)
        {
            _hub.Npc.GiftGivenToNpc -= OnGiftGivenToNpc;
        }

        if (_hub.NpcCombatSupport is not null)
        {
            _hub.NpcCombatSupport.HostileKilledNearby -= OnHostileKilledNearby;
        }

        if (_hub.Crime is not null)
        {
            _hub.Crime.CrimeCommitted -= OnCrimeCommitted;
        }

        StopAllActors();
    }
}
