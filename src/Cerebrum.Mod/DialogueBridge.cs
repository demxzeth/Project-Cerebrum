using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Cerebrum.Core.Audio;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Gameplay;
using Cerebrum.Core.Llm;
using Cerebrum.Core.Localization;
using Cerebrum.Core.Memory;
using Cerebrum.Core.Prompts;
using Cerebrum.Core.Tools;
using Cerebrum.Mod.Coop;
using Cerebrum.Mod.Gameplay;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Game;
using Longhouse.Patching;
using Longhouse.UE5;

namespace Cerebrum.Mod;

/// <summary>
/// Bridges UE 4.27 <c>UI_Dialogue_C</c>, <c>UI_Reply_C</c>, and <c>UI_ChatterText</c> hooks with
/// <see cref="UmgDialogueButtonInjector"/>, <see cref="FreeTextInputController"/>,
/// <see cref="DialoguePromptBuilder"/>, <see cref="ILlmClient"/>, <see cref="IMemoryStore"/>,
/// <see cref="NpcDossierStore"/>, <see cref="VanillaActionExecutor"/>, and <see cref="AmbientChatterBridge"/>.
/// </summary>
public sealed class DialogueBridge : IDisposable
{
    private const int GeneratingAnimationIntervalMs = 350;
    private const int DisposeWaitTimeoutMs = 2000;

    private readonly string _modId;
    private readonly CerebrumConfig _config;
    private readonly NpcContextExtractor _npcExtractor;
    private readonly FreeTextInputController _inputController;
    private readonly UmgDialogueButtonInjector _buttonInjector;
    private readonly DialoguePromptBuilder _promptBuilder;
    private readonly ILlmClient _llmClient;
    private readonly IMemoryStore _memoryStore;
    private readonly NpcDossierStore _dossierStore;
    private readonly RumorService _rumorService;
    private readonly MemorySummarizer _summarizer;
    private readonly VanillaActionExecutor _actionExecutor;
    private readonly AmbientChatterBridge _ambientChatterBridge;
    private readonly ITtsClient? _ttsClient;
    private readonly ISpeechToTextClient? _sttClient;
    private readonly GeminiLiveClient _geminiLiveClient = new();
    private readonly AudioPlaybackService? _audioPlayback;
    private readonly MicrophoneRecorder? _micRecorder;
    private readonly Func<WorldContext> _worldContextProvider;
    private readonly Func<long> _saveGenerationProvider;
    private readonly Func<CancellationToken> _sessionTokenProvider;
    private readonly Func<CerebrumConfig> _configSnapshotProvider;
    private readonly Func<bool> _isMemoryHealthyProvider;
    private readonly LonghouseGameplayHub? _gameplayHub;
    private readonly CampaignLedger? _campaignLedger;
    private readonly IOverlayNotificationService? _overlay;
    private readonly SpatialVoiceService? _spatialVoice;
    private readonly Action? _onNewGameMenuOpened;
    private readonly IGameThreadDispatcher _dispatcher;
    private readonly ILogger _logger;

    private readonly object _stateSync = new();
    private readonly ConcurrentDictionary<long, Task> _backgroundTasks = new();
    private long _nextBackgroundTaskId;
    private IDisposable? _constructHook;
    private IDisposable? _destructHook;
    private IDisposable? _mouseSelectReplyHook;
    private IDisposable? _replyClickedHook;
    private IDisposable? _replyHoveredHook;

    private nint _activeDialoguePtr;
    private NpcProfile _activeNpc = new("npc_unknown", "Villager");
    private int _isGenerating;
    private long _activeRequestId;
    private CancellationTokenSource? _activeRequestCts;
    private CancellationTokenSource? _activeTtsCts;
    private CancellationTokenSource? _activeSttCts;
    private Timer? _generatingAnimTimer;
    private int _generatingAnimFrameIndex;
    private const int PostSubmitClickBlockMs = 600;
    private const int ContextCaptureTimeoutMs = 4000;
    private long _blockVanillaClicksUntilTicks;
    private nint _cachedContextDialoguePtr;
    private bool _hasCachedContext;
    private VillageConditionContext? _cachedVillageCtx;
    private NearbyListenerContext? _cachedListenerCtx;
    private string? _cachedNearbyNpcsSummary;
    private volatile bool _isDevDialogueMode;
    private volatile bool _isNativeCustomMenuOpen;
    private volatile bool _usingNativeDialogueUi;
    private volatile bool _isNpcCardVisible;
    private volatile bool _disposed;

    public DialogueBridge(
        string modId,
        CerebrumConfig config,
        NpcContextExtractor npcExtractor,
        FreeTextInputController inputController,
        DialoguePromptBuilder promptBuilder,
        ILlmClient llmClient,
        IMemoryStore memoryStore,
        NpcDossierStore dossierStore,
        RumorService rumorService,
        MemorySummarizer summarizer,
        VanillaActionExecutor actionExecutor,
        AmbientChatterBridge ambientChatterBridge,
        Func<WorldContext> worldContextProvider,
        Func<long> saveGenerationProvider,
        Func<CancellationToken> sessionTokenProvider,
        IGameThreadDispatcher dispatcher,
        ILogger logger,
        ITtsClient? ttsClient = null,
        ISpeechToTextClient? sttClient = null,
        AudioPlaybackService? audioPlayback = null,
        MicrophoneRecorder? micRecorder = null,
        Func<CerebrumConfig>? configSnapshotProvider = null,
        Func<bool>? isMemoryHealthyProvider = null,
        LonghouseGameplayHub? gameplayHub = null,
        CampaignLedger? campaignLedger = null,
        Action? onNewGameMenuOpened = null,
        IOverlayNotificationService? overlay = null,
        SpatialVoiceService? spatialVoice = null)
    {
        _modId = modId ?? throw new ArgumentNullException(nameof(modId));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _npcExtractor = npcExtractor ?? throw new ArgumentNullException(nameof(npcExtractor));
        _inputController = inputController ?? throw new ArgumentNullException(nameof(inputController));
        _buttonInjector = new UmgDialogueButtonInjector();
        _promptBuilder = promptBuilder ?? throw new ArgumentNullException(nameof(promptBuilder));
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _memoryStore = memoryStore ?? throw new ArgumentNullException(nameof(memoryStore));
        _dossierStore = dossierStore ?? throw new ArgumentNullException(nameof(dossierStore));
        _rumorService = rumorService ?? throw new ArgumentNullException(nameof(rumorService));
        _summarizer = summarizer ?? throw new ArgumentNullException(nameof(summarizer));
        _actionExecutor = actionExecutor ?? throw new ArgumentNullException(nameof(actionExecutor));
        _ambientChatterBridge = ambientChatterBridge ?? throw new ArgumentNullException(nameof(ambientChatterBridge));
        _worldContextProvider = worldContextProvider ?? throw new ArgumentNullException(nameof(worldContextProvider));
        _saveGenerationProvider = saveGenerationProvider ?? throw new ArgumentNullException(nameof(saveGenerationProvider));
        _sessionTokenProvider = sessionTokenProvider ?? throw new ArgumentNullException(nameof(sessionTokenProvider));
        _configSnapshotProvider = configSnapshotProvider ?? (() => _config.CreateSnapshot());
        _isMemoryHealthyProvider = isMemoryHealthyProvider ?? (() => true);
        _gameplayHub = gameplayHub;
        _campaignLedger = campaignLedger;
        _overlay = overlay;
        _spatialVoice = spatialVoice;
        _onNewGameMenuOpened = onNewGameMenuOpened;
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ttsClient = ttsClient;
        _sttClient = sttClient;
        _audioPlayback = audioPlayback;
        _micRecorder = micRecorder;

        _inputController.MessageSubmitted += OnFreeTextSubmitted;
        _inputController.PushToTalkPressed += OnPushToTalkPressed;
        _inputController.PushToTalkReleased += OnPushToTalkReleased;
        _inputController.InputModeChanged += OnInputModeChanged;
        _inputController.NpcCardTogglePressed += OnNpcCardTogglePressed;
    }

    public bool HasActiveDialogue => GetActiveDialoguePtr() != 0;

    /// <summary>Optional co-op hooks (remote host LLM generation + memory attribution/sync).</summary>
    public ICoopDialogueHooks? CoopHooks { get; set; }

    public void RegisterHooks(UFunctionHookRegistry hooks)
    {
        ArgumentNullException.ThrowIfNull(hooks);

        _constructHook = hooks.Register(
            _modId,
            UeCompatibility.ConstructShortName,
            UFunctionHookPhase.Postfix,
            OnConstruct);

        _destructHook = hooks.Register(
            _modId,
            UeCompatibility.DestructFunction,
            UFunctionHookPhase.Prefix,
            OnDestruct);

        _mouseSelectReplyHook = hooks.Register(
            _modId,
            UeCompatibility.MouseSelectReplyFunction,
            UFunctionHookPhase.Prefix,
            OnMouseSelectReply);

        _replyClickedHook = hooks.Register(
            _modId,
            UeCompatibility.ReplyButtonClickedFunction,
            UFunctionHookPhase.Prefix,
            OnReplyButtonClicked);

        _replyHoveredHook = hooks.Register(
            _modId,
            UeCompatibility.ReplyButtonHoveredFunction,
            UFunctionHookPhase.Prefix,
            OnReplyButtonHovered);

        _logger.Info(
            "[Cerebrum] Registered dialogue UFunction hooks: " +
            "Construct (Postfix), UI_Dialogue_C.Destruct (Prefix), UI_Dialogue_C.MouseSelectReply (Prefix), " +
            "UI_Reply_C.OnButtonClickedEvent (Prefix), UI_Reply_C.OnButtonHoverEvent (Prefix).");
    }

    /// <summary>
    /// Cancels in-flight dialogue/TTS/STT work and resets session state when a save slot is switched.
    /// Returns true if all tracked background tasks drained within the timeout.
    /// </summary>
    public bool ResetForSaveChange()
    {
        lock (_stateSync)
        {
            _activeDialoguePtr = 0;
            _activeNpc = new("npc_unknown", "Villager");
            ResetDialogueContextCacheLocked();
            CancelActiveRequestsLocked();
        }

        _audioPlayback?.Stop();
        _micRecorder?.StopAndBuildWav();
        _isDevDialogueMode = false;
        _isNativeCustomMenuOpen = false;
        _usingNativeDialogueUi = false;
        _isNpcCardVisible = false;
        _overlay?.DismissToast("cerebrum_npc_card");
        _inputController.SetBusy(false);
        _inputController.OnDialogueClosed(0);
        _buttonInjector.Reset();

        return DrainBackgroundTasks(DisposeWaitTimeoutMs);
    }

    private void OnConstruct(UFunctionHookContext ctx)
    {
        if (_disposed || ctx.UObject == 0)
        {
            return;
        }

        try
        {
            var obj = new UObject(ctx.UObject);
            string? clsName = obj.GetClass()?.GetName();
            if (string.IsNullOrEmpty(clsName))
            {
                return;
            }

            if (clsName == UeCompatibility.DialogueClassName)
            {
                HandleDialogueConstruct(ctx.UObject, obj);
            }
            else if (clsName == UeCompatibility.ReplyClassName)
            {
                HandleReplyConstruct(ctx.UObject, obj);
            }
            else if (clsName.Contains(UeCompatibility.ChatterTextClassSubstring, StringComparison.OrdinalIgnoreCase))
            {
                WorldContext liveWorld = _gameplayHub?.BuildLiveWorldContext(_worldContextProvider()) ?? _worldContextProvider();
                _ambientChatterBridge.OnChatterWidgetConstructed(obj, liveWorld);
            }
            else if (clsName.Contains("UI_NewGameConfigurationMenu", StringComparison.OrdinalIgnoreCase))
            {
                _onNewGameMenuOpened?.Invoke();
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum] Error in OnConstruct: {ex.Message}");
        }
    }

    private void HandleDialogueConstruct(nint dialoguePtr, UObject dialogue)
    {
        UeCompatibility.CheckDialogueWidgetsOnce(dialogue, _logger);

        string widgetName = SafeGetFullName(dialogue);
        NpcProfile extracted = _npcExtractor.ExtractFromDialogue(dialogue, _logger);
        if (_gameplayHub is not null)
        {
            extracted = _gameplayHub.EnrichNpcProfile(extracted, dialoguePtr);
        }

        NpcProfile npc = EnrichNpcWithDossier(extracted);

        lock (_stateSync)
        {
            _activeDialoguePtr = dialoguePtr;
            _activeNpc = npc;
            ResetDialogueContextCacheLocked();
            CancelActiveRequestsLocked();
        }

        CerebrumConfig cfg = _configSnapshotProvider();
        _isDevDialogueMode = false;
        _isNativeCustomMenuOpen = false;
        _usingNativeDialogueUi = false;
        Interlocked.Exchange(ref _blockVanillaClicksUntilTicks, 0);
        SuppressConfirmWithFallback(dialoguePtr, false);
        _buttonInjector.Reset();
        _inputController.SetBusy(false);

        _inputController.Language = cfg.Language;
        _inputController.IsEnabled = cfg.EnableAiDialogue;
        _inputController.ToggleHotkeyVk = cfg.FreeTextToggleHotkeyVk;
        _inputController.IsPushToTalkEnabled = cfg.IsAnyVoiceInputEnabled;
        _inputController.PushToTalkVk = cfg.SttPushToTalkVk;
        _inputController.OnDialogueOpened(dialoguePtr);
        bool hookReady = _inputController.EnsureHookInstalled();

        _logger.Info(
            $"[Cerebrum] UI_Dialogue_C Construct detected! widget='{widgetName}' (0x{dialoguePtr:X}), " +
            $"npcId='{npc.NpcId}', name='{npc.DisplayName}', knowsPlayer={npc.KnowsPlayerName}, " +
            $"affection={npc.Affection}, mood={npc.Mood}, win32HookReady={hookReady}, hwnd=0x{_inputController.HookedHwnd:X}, " +
            $"enableStt={cfg.EnableStt}, pttVk=0x{cfg.SttPushToTalkVk:X}, micDevice={cfg.SttMicrophoneDeviceIndex}.");

        if (cfg.EnableAiDialogue)
        {
            _dispatcher.Enqueue(() =>
            {
                if (!_disposed && dialoguePtr == GetActiveDialoguePtr())
                {
                    RefreshNpcProfileIfNeeded(dialoguePtr);
                    InjectTopMenuButton(dialoguePtr, cfg.Language);
                    DetectMerchantRoleIfNeeded(dialoguePtr);
                }
            });
        }
    }

    private void HandleReplyConstruct(nint replyPtr, UObject replyObj)
    {
        nint dialoguePtr = GetActiveDialoguePtr();
        CerebrumConfig cfg = _configSnapshotProvider();
        if (dialoguePtr == 0 || !cfg.EnableAiDialogue)
        {
            return;
        }

        if (_buttonInjector.IsInjectedButton(replyPtr))
        {
            _buttonInjector.ReapplyInjectedButtonText(replyPtr, cfg.Language, _logger);
            return;
        }

        if (_buttonInjector.IsInjecting)
        {
            return;
        }

        _buttonInjector.InspectVanillaReplyForDiagnostics(dialoguePtr, replyObj, _logger);

        _dispatcher.Enqueue(() =>
        {
            if (!_disposed && dialoguePtr == GetActiveDialoguePtr())
            {
                RefreshNpcProfileIfNeeded(dialoguePtr);
                if (!_isNativeCustomMenuOpen)
                {
                    InjectTopMenuButton(dialoguePtr, _configSnapshotProvider().Language);
                }

                DetectMerchantRoleIfNeeded(dialoguePtr);
            }
        });
    }

    private void OnReplyButtonClicked(UFunctionHookContext ctx)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        if (_disposed || !cfg.EnableAiDialogue || ctx.UObject == 0)
        {
            return;
        }

        nint dialoguePtr = GetActiveDialoguePtr();
        if (ctx.UObject == _buttonInjector.PcButtonPtr && _buttonInjector.PcButtonPtr != 0)
        {
            ctx.SkipOriginal = true;
            ArmPostSubmitVanillaClickBlock();
            _logger.Info($"[Cerebrum] [Project Cerebrum] menu clicked! (button=0x{ctx.UObject:X}, dialogue=0x{dialoguePtr:X})");
            if (dialoguePtr != 0)
            {
                SuppressConfirmWithFallback(dialoguePtr, true);
                RefreshNpcProfileIfNeeded(dialoguePtr);
                _buttonInjector.OpenSubmenu(dialoguePtr, _logger, cfg.Language, cfg.EnableDevMode);
            }
        }
        else if (ctx.UObject == _buttonInjector.DialogOptionButtonPtr && _buttonInjector.DialogOptionButtonPtr != 0)
        {
            ctx.SkipOriginal = true;
            ArmPostSubmitVanillaClickBlock();
            _isDevDialogueMode = false;
            _logger.Info($"[Cerebrum] [PC] - Dialogue clicked! (button=0x{ctx.UObject:X}, dialogue=0x{dialoguePtr:X})");
            if (dialoguePtr != 0)
            {
                _buttonInjector.OpenInputMenu(dialoguePtr, _logger, cfg.Language);
                SuppressConfirmWithFallback(dialoguePtr, true);
                RefreshNpcProfileIfNeeded(dialoguePtr);
                _inputController.Language = cfg.Language;
                _inputController.IsDevModePrefix = false;
                _inputController.EnterInputMode();
            }
        }
        else if (ctx.UObject == _buttonInjector.DevOptionButtonPtr && _buttonInjector.DevOptionButtonPtr != 0)
        {
            ctx.SkipOriginal = true;
            ArmPostSubmitVanillaClickBlock();
            _isDevDialogueMode = true;
            _logger.Info($"[Cerebrum] [PC - DEV] - Dialogue clicked! (button=0x{ctx.UObject:X}, dialogue=0x{dialoguePtr:X})");
            if (dialoguePtr != 0)
            {
                _buttonInjector.OpenInputMenu(dialoguePtr, _logger, cfg.Language);
                SuppressConfirmWithFallback(dialoguePtr, true);
                RefreshNpcProfileIfNeeded(dialoguePtr);
                _inputController.Language = cfg.Language;
                _inputController.IsDevModePrefix = true;
                _inputController.EnterInputMode();
                _inputController.FlushDialogueText(dialoguePtr, CerebrumStrings.Get(cfg.Language, "DevModeEntered"));
            }
        }
        else if (ctx.UObject == _buttonInjector.InputPromptButtonPtr && _buttonInjector.InputPromptButtonPtr != 0)
        {
            ctx.SkipOriginal = true;
            ArmPostSubmitVanillaClickBlock();
            if (dialoguePtr != 0 && !_inputController.IsInputModeActive && Volatile.Read(ref _isGenerating) == 0)
            {
                _inputController.Language = cfg.Language;
                _inputController.EnterInputMode();
            }
        }
        else if (ctx.UObject == _buttonInjector.BackOptionButtonPtr && _buttonInjector.BackOptionButtonPtr != 0)
        {
            ctx.SkipOriginal = true;
            ArmPostSubmitVanillaClickBlock();
            _isDevDialogueMode = false;
            _inputController.IsDevModePrefix = false;
            _logger.Info($"[Cerebrum] Submenu Back clicked! (button=0x{ctx.UObject:X}, dialogue=0x{dialoguePtr:X})");
            if (dialoguePtr != 0)
            {
                _inputController.ExitInputModeSilently();
                _buttonInjector.CloseSubmenu(dialoguePtr, _logger, cfg.Language);
                SuppressConfirmWithFallback(dialoguePtr, false);
            }
        }
        else if (!_usingNativeDialogueUi &&
                 (_inputController.IsInputModeActive ||
                  _buttonInjector.IsSubmenuOpen ||
                  _buttonInjector.IsInputMenuOpen ||
                  Volatile.Read(ref _isGenerating) != 0 ||
                  IsPostSubmitVanillaClickBlocked()))
        {
            ctx.SkipOriginal = true;
            _logger.Debug("[Cerebrum] Suppressed vanilla UI_Reply_C click while Cerebrum input/menu is active.");
        }
        else if (!_isNativeCustomMenuOpen)
        {
            // Vanilla reply clicked: reset DEV mode.
            _isDevDialogueMode = false;
            _inputController.IsDevModePrefix = false;
        }
    }

    private void OnReplyButtonHovered(UFunctionHookContext ctx)
    {
        if (_disposed || !_configSnapshotProvider().EnableAiDialogue || ctx.UObject == 0)
        {
            return;
        }

        if (_buttonInjector.IsInjectedButton(ctx.UObject))
        {
            ctx.SkipOriginal = true;
            _buttonInjector.SetHoveredInjectedButton(ctx.UObject);
        }
        else
        {
            _buttonInjector.ClearInjectedHover();
            if (!_inputController.IsInputModeActive &&
                !_buttonInjector.IsSubmenuOpen &&
                !_buttonInjector.IsInputMenuOpen &&
                !_isNativeCustomMenuOpen &&
                Volatile.Read(ref _isGenerating) == 0)
            {
                SuppressConfirmWithFallback(GetActiveDialoguePtr(), false);
            }
        }
    }

    private void OnMouseSelectReply(UFunctionHookContext ctx)
    {
        if (_disposed || !_configSnapshotProvider().EnableAiDialogue)
        {
            return;
        }

        if (_inputController.IsInputModeActive ||
            _buttonInjector.IsSubmenuOpen ||
            _buttonInjector.IsInputMenuOpen ||
            _isNativeCustomMenuOpen ||
            Volatile.Read(ref _isGenerating) != 0 ||
            IsPostSubmitVanillaClickBlocked())
        {
            ctx.SkipOriginal = true;
        }
        else
        {
            _buttonInjector.ClearInjectedHover();
        }
    }

    private void OnDestruct(UFunctionHookContext ctx)
    {
        if (_disposed || ctx.UObject == 0)
        {
            return;
        }

        bool wasActive = false;
        lock (_stateSync)
        {
            if (_activeDialoguePtr == ctx.UObject)
            {
                wasActive = true;
                _activeDialoguePtr = 0;
                ResetDialogueContextCacheLocked();
                CancelActiveRequestsLocked();
            }
        }

        if (wasActive)
        {
            _isDevDialogueMode = false;
            _isNativeCustomMenuOpen = false;
            _usingNativeDialogueUi = false;
            _isNpcCardVisible = false;
            _overlay?.DismissToast("cerebrum_npc_card");
            _audioPlayback?.Stop();
            _micRecorder?.StopAndBuildWav();
            _inputController.SetBusy(false);
            _buttonInjector.Reset();
        }

        _inputController.OnDialogueClosed(ctx.UObject);
        _logger.Info($"[Cerebrum] Destruct fired for UI_Dialogue_C (0x{ctx.UObject:X}), wasActive={wasActive}.");
    }

    private void RefreshNpcProfileIfNeeded(nint dialoguePtr)
    {
        if (dialoguePtr == 0)
        {
            return;
        }

        bool needsRefresh;
        lock (_stateSync)
        {
            needsRefresh = _activeDialoguePtr == dialoguePtr &&
                           (_activeNpc.NpcId == "npc_unknown" || _activeNpc.DisplayName == "Villager");
        }

        if (!needsRefresh)
        {
            DetectMerchantRoleIfNeeded(dialoguePtr);
            return;
        }

        NpcProfile extracted = _npcExtractor.ExtractFromDialogue(dialoguePtr, _logger);
        if (_gameplayHub is not null)
        {
            extracted = _gameplayHub.EnrichNpcProfile(extracted, dialoguePtr);
        }

        NpcProfile refreshed = EnrichNpcWithDossier(extracted);
        lock (_stateSync)
        {
            if (_activeDialoguePtr == dialoguePtr)
            {
                _activeNpc = refreshed;
            }
        }

        DetectMerchantRoleIfNeeded(dialoguePtr);
    }

    private void DetectMerchantRoleIfNeeded(nint dialoguePtr)
    {
        if (dialoguePtr == 0 || !_buttonInjector.HasMerchantVanillaReply(dialoguePtr))
        {
            return;
        }

        string? detectedForName = null;
        lock (_stateSync)
        {
            if (_activeDialoguePtr != dialoguePtr)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(_activeNpc.RoleOrOccupation) ||
                string.Equals(_activeNpc.RoleOrOccupation, "Villager", StringComparison.OrdinalIgnoreCase))
            {
                _activeNpc = _activeNpc with { RoleOrOccupation = "Merchant / Trader" };
                detectedForName = _activeNpc.DisplayName;
            }
        }

        if (detectedForName != null)
        {
            _logger.Info($"[Cerebrum] Detected merchant role from vanilla trade reply for '{detectedForName}'.");
        }
    }

    private NpcProfile EnrichNpcWithDossier(NpcProfile npc)
    {
        if (IsEphemeralNpcId(npc.NpcId))
        {
            return npc;
        }

        try
        {
            if (_dossierStore.IsInitialized)
            {
                NpcDossier dossier = _dossierStore.LoadOrCreate(npc);
                NpcProfile enriched = dossier.EnrichProfile(npc);
                if (CoopHooks is { } hooks)
                {
                    enriched = enriched with
                    {
                        CurrentPlayerGuid = hooks.LocalPlayerGuid ?? enriched.CurrentPlayerGuid,
                        CurrentPlayerDisplayName = hooks.LocalPlayerDisplayName ?? enriched.CurrentPlayerDisplayName
                    };
                }

                return enriched;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum] Failed to load NPC dossier for '{npc.NpcId}': {ex.Message}");
        }

        return npc;
    }

    private void OnFreeTextSubmitted(nint dialoguePtr, string playerMessage)
    {
        ArmPostSubmitVanillaClickBlock();
        CerebrumConfig cfg = _configSnapshotProvider();
        if (_disposed || !cfg.EnableAiDialogue || dialoguePtr == 0 || string.IsNullOrWhiteSpace(playerMessage))
        {
            return;
        }

        WorldContext baseWorld = _worldContextProvider();
        long saveGeneration = _saveGenerationProvider();
        bool isDevMode = _isDevDialogueMode;

        long requestId;
        NpcProfile npc;
        CancellationTokenSource requestCts;

        lock (_stateSync)
        {
            if (_disposed || dialoguePtr != _activeDialoguePtr || _activeDialoguePtr == 0)
            {
                return;
            }

            try
            {
                requestCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionTokenProvider());
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _isGenerating, 1, 0) != 0)
            {
                requestCts.Dispose();
                return;
            }

            if (!isDevMode && !IsEphemeralNpcId(_activeNpc.NpcId))
            {
                string? introducedName = NpcDossierStore.DetectPlayerSelfIntroduction(playerMessage, baseWorld.PlayerName);
                if (!string.IsNullOrWhiteSpace(introducedName) &&
                    ToolCallParser.ValidatePlayerName(introducedName, out string sanitizedName))
                {
                    try
                    {
                        if (_dossierStore.IsInitialized)
                        {
                            _dossierStore.RecordIntroduction(_activeNpc.NpcId, sanitizedName);
                            if (CoopHooks is { LocalPlayerGuid: { } introGuid, LocalPlayerDisplayName: { } introDisplayName })
                            {
                                _dossierStore.RecordKnownPlayer(_activeNpc.NpcId, introGuid, introDisplayName, knowsName: true);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn($"[Cerebrum] Failed to record player introduction: {ex.Message}");
                    }

                    _activeNpc = _activeNpc with
                    {
                        KnowsPlayerName = true,
                        KnownPlayerName = sanitizedName
                    };
                    _logger.Info($"[Cerebrum] Player self-introduction detected: npc='{_activeNpc.NpcId}', name='{sanitizedName}'.");
                }
            }

            npc = _activeNpc;
            requestId = Interlocked.Increment(ref _activeRequestId);
            CancelCtsOnlyLocked(ref _activeRequestCts);
            _activeRequestCts = requestCts;

            _audioPlayback?.Stop();
            _inputController.SetBusy(true);
            StartGeneratingAnimation(dialoguePtr);
        }

        TrackBackgroundTask(
            () => GenerateAndApplyReplyAsync(dialoguePtr, npc, baseWorld, playerMessage, requestId, saveGeneration, requestCts, isDevMode));
    }

    private async Task GenerateAndApplyReplyAsync(
        nint dialoguePtr,
        NpcProfile npc,
        WorldContext baseWorld,
        string playerMessage,
        long requestId,
        long saveGeneration,
        CancellationTokenSource requestCts,
        bool isDevMode = false)
    {
        CancellationToken cancellationToken = requestCts.Token;
        CerebrumConfig cfg = _configSnapshotProvider();
        string finalDisplayReply = cfg.GetFallbackReply();
        string? lastValidStreamedPreview = null;
        var sw = Stopwatch.StartNew();
        bool isEphemeralNpc = IsEphemeralNpcId(npc.NpcId);
        bool memoryHealthy = _isMemoryHealthyProvider();

        try
        {
            if (cancellationToken.IsCancellationRequested || saveGeneration != _saveGenerationProvider())
            {
                return;
            }

            (WorldContext world, ActiveGameplayContext? gameplayContext) =
                await CaptureContextOnGameThreadAsync(dialoguePtr, npc, baseWorld, cfg, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || saveGeneration != _saveGenerationProvider())
            {
                return;
            }

            double inGameDay = GameDayCalculator.ComputeInGameDay(world);

            // Co-op guest in host-LLM mode: the host generates the reply (serialized per NPC,
            // single memory writer) and returns only the final text; tools stay local-only.
            if (!isDevMode && CoopHooks is { ShouldUseRemoteLlm: true } coopHooks)
            {
                string? remoteReply = await coopHooks.GenerateRemoteReplyAsync(npc, playerMessage, world, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(remoteReply))
                {
                    finalDisplayReply = DialoguePromptBuilder.ExtractAsideRemark(
                        DialoguePromptBuilder.StripMemoryRecallMarkers(remoteReply.Trim()),
                        out _,
                        out _);
                    if (string.IsNullOrWhiteSpace(finalDisplayReply))
                    {
                        finalDisplayReply = cfg.GetFallbackReply();
                    }

                    _logger.Info($"[Cerebrum][Coop] Remote host reply received for npc='{npc.NpcId}' (len={finalDisplayReply.Length}).");
                    if (saveGeneration == _saveGenerationProvider() && !cancellationToken.IsCancellationRequested)
                    {
                        TriggerNpcTtsAsync(dialoguePtr, npc, finalDisplayReply);
                    }

                    return;
                }

                _logger.Warn("[Cerebrum][Coop] Remote host generation returned nothing; falling back to local generation.");
            }

            bool useMemory = !isEphemeralNpc && memoryHealthy;
            ConversationSummary? summary = useMemory ? _memoryStore.GetSummary(npc.NpcId) : null;
            IReadOnlyList<NpcMemoryFact> memories = useMemory ? _memoryStore.GetMemories(npc.NpcId, limit: 16) : Array.Empty<NpcMemoryFact>();
            IReadOnlyList<DialogueTurnRecord> recentTurns = useMemory ? _memoryStore.GetRecentTurns(npc.NpcId, cfg.SlidingWindowTurns) : Array.Empty<DialogueTurnRecord>();
            IReadOnlyList<VillageRumor> rumors = useMemory ? _rumorService.GetRelevantRumors(npc.Settlement, inGameDay, limit: 3) : Array.Empty<VillageRumor>();

            PromptPayload payload = _promptBuilder.Build(
                npc,
                world,
                summary,
                memories,
                recentTurns,
                playerMessage,
                rumors: rumors,
                configOverride: cfg,
                gameplayContext: gameplayContext,
                isDevMode: isDevMode);

            bool enableToolsForRequest = isDevMode || cfg.EnableToolCalling;
            _logger.Info(
                $"[Cerebrum] Sending LLM request #{requestId}: npc='{npc.NpcId}' ({npc.DisplayName}), ephemeral={isEphemeralNpc}, devMode={isDevMode}, " +
                $"knowsPlayer={npc.KnowsPlayerName}, model='{cfg.Model}', endpoint='{cfg.ResolveChatCompletionsUrl()}', " +
                $"streaming={cfg.EnableStreaming}, tools={enableToolsForRequest}, messages={payload.Messages.Count}, rumors={rumors.Count}, playerMsgLen={playerMessage.Length}.");

            var streamBuffer = new StringBuilder();
            async Task<LlmCompletionResult> InvokeLlmAsync(
                IReadOnlyList<ChatMessage> requestMessages,
                bool includeToolsForCall)
            {
                if (cfg.EnableStreaming)
                {
                    streamBuffer.Clear();
                    return await _llmClient.StreamChatAsync(
                        requestMessages,
                        delta =>
                        {
                            if (string.IsNullOrEmpty(delta) ||
                                cancellationToken.IsCancellationRequested ||
                                saveGeneration != _saveGenerationProvider())
                            {
                                return;
                            }

                            streamBuffer.Append(delta);
                            string preview = ToolCallParser.StripToolCallPreview(
                                DialoguePromptBuilder.StripAsideRemarkPreview(
                                    DialoguePromptBuilder.StripMemoryRecallMarkers(streamBuffer.ToString())));
                            if (!string.IsNullOrWhiteSpace(preview))
                            {
                                Volatile.Write(ref lastValidStreamedPreview, preview);
                                StopGeneratingAnimation();
                                _inputController.UpdateStreamingText(dialoguePtr, preview);
                            }
                        },
                        includeTools: includeToolsForCall,
                        cancellationToken).ConfigureAwait(false);
                }

                return await _llmClient.CompleteChatAsync(
                    requestMessages,
                    includeTools: includeToolsForCall,
                    cancellationToken).ConfigureAwait(false);
            }

            LlmCompletionResult result = await InvokeLlmAsync(payload.Messages, enableToolsForRequest).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested || saveGeneration != _saveGenerationProvider())
            {
                return;
            }

            sw.Stop();
            string rawReply = result.Content?.Trim() ?? string.Empty;
            string ttftText = result.TimeToFirstToken.HasValue
                ? $"{result.TimeToFirstToken.Value.TotalMilliseconds:F0}ms"
                : "n/a";
            string totalText = result.TotalDuration.HasValue
                ? $"{result.TotalDuration.Value.TotalMilliseconds:F0}ms"
                : $"{sw.ElapsedMilliseconds}ms";

            _logger.Info(
                $"[Cerebrum] LLM telemetry #{requestId}: npc='{npc.NpcId}', provider='{result.ProviderUsed ?? cfg.Provider.ToString()}', " +
                $"usedFallback={result.UsedFallback}, TTFT={ttftText}, total={totalText}, len={rawReply.Length}, " +
                $"promptTokens={result.PromptTokens}, completionTokens={result.CompletionTokens}, " +
                $"cachedTokens={result.CachedPromptTokens}, nativeTools={result.NativeToolCalls?.Count ?? 0}, finishReason='{result.FinishReason}'.");

            if (!string.IsNullOrWhiteSpace(rawReply) || (result.NativeToolCalls is { Count: > 0 }))
            {
                ParsedAssistantReply parsed = ToolCallParser.Parse(rawReply);

                IReadOnlyList<ToolCallRequest> nativeCalls = result.NativeToolCalls is { Count: > 0 }
                    ? ToolCallParser.FromNativeToolCalls(result.NativeToolCalls)
                    : Array.Empty<ToolCallRequest>();
                IReadOnlyList<ToolCallRequest> mergedToolCalls = ToolCallParser.MergeAndDeduplicate(parsed.ToolCalls, nativeCalls);

                if (useMemory && !isDevMode)
                {
                    IReadOnlyList<string> mentionedUids = DialoguePromptBuilder.ExtractMentionedMemoryUids(parsed.VisibleText);
                    if (mentionedUids.Count > 0)
                    {
                        _memoryStore.MarkMemoriesDiscussed(npc.NpcId, mentionedUids, inGameDay);
                    }
                }

                string cleaned = DialoguePromptBuilder.StripMemoryRecallMarkers(parsed.VisibleText);
                string withoutAside = DialoguePromptBuilder.ExtractAsideRemark(cleaned, out _, out string? asideText);

                List<string>? devToolSummaries = isDevMode ? new List<string>() : null;
                var toolOutcomes = new List<string>();
                if (enableToolsForRequest && mergedToolCalls.Count > 0)
                {
                    foreach (ToolCallRequest tc in mergedToolCalls)
                    {
                        ToolExecutionResult execRes = await _actionExecutor.ExecuteAsync(
                            dialoguePtr,
                            npc,
                            tc,
                            UpdateActiveNpcPlayerName,
                            UpdateActiveNpcIntProperty).ConfigureAwait(false);
                        _logger.Info($"[Cerebrum][Tool] Auto-executed '{tc.Name}': success={execRes.Success}, msg='{execRes.Message}'.");
                        toolOutcomes.Add($"{tc.Name}: {(execRes.Success ? "OK" : "FAIL")} - {execRes.Message}");
                        devToolSummaries?.Add($"[Tool: {tc.Name} -> {(execRes.Success ? "OK" : "FAIL")}: {execRes.Message}]");
                    }
                }

                if (string.IsNullOrWhiteSpace(withoutAside) && enableToolsForRequest && mergedToolCalls.Count > 0)
                {
                    // Responses with finish_reason=tool_calls often contain no assistant text at all.
                    // Ask the model for the actual in-character line in a follow-up call with tools disabled.
                    bool useRuNote = (cfg.Language ?? "en").StartsWith("ru", StringComparison.OrdinalIgnoreCase);
                    string outcomeText = toolOutcomes.Count > 0 ? string.Join("; ", toolOutcomes) : "none";
                    string followUpNote = useRuNote
                        ? $"Служебное примечание: действия инструментов уже выполнены ({outcomeText}). Не вызывай инструменты снова. Ответь персонажу естественной репликой на последнее сообщение игрока и не упоминай это примечание."
                        : $"System note: tool actions have already been executed ({outcomeText}). Do not call any tools again. Reply in character to the player's last message with natural spoken dialogue and do not mention this note.";

                    var followUpMessages = new List<ChatMessage>(payload.Messages.Count + 1);
                    followUpMessages.AddRange(payload.Messages);
                    followUpMessages.Add(new ChatMessage(ChatRole.System, followUpNote));

                    var followUpSw = Stopwatch.StartNew();
                    LlmCompletionResult followUpResult = await InvokeLlmAsync(followUpMessages, includeToolsForCall: false).ConfigureAwait(false);
                    followUpSw.Stop();
                    if (cancellationToken.IsCancellationRequested || saveGeneration != _saveGenerationProvider())
                    {
                        return;
                    }

                    string followUpRaw = followUpResult.Content?.Trim() ?? string.Empty;
                    ParsedAssistantReply followUpParsed = ToolCallParser.Parse(followUpRaw);
                    string followUpCleaned = DialoguePromptBuilder.StripMemoryRecallMarkers(followUpParsed.VisibleText);
                    string followUpVisible = DialoguePromptBuilder.ExtractAsideRemark(followUpCleaned, out _, out string? followUpAside);
                    _logger.Info(
                        $"[Cerebrum] LLM tool follow-up #{requestId}: npc='{npc.NpcId}', total={followUpSw.ElapsedMilliseconds}ms, " +
                        $"len={followUpRaw.Length}, completionTokens={followUpResult.CompletionTokens}, finishReason='{followUpResult.FinishReason}'.");
                    if (!string.IsNullOrWhiteSpace(followUpVisible))
                    {
                        withoutAside = followUpVisible;
                        asideText = followUpAside;
                    }
                }

                withoutAside = DialogueReplyGuard.ResolveFinalReply(
                    withoutAside,
                    Volatile.Read(ref lastValidStreamedPreview),
                    hadToolCalls: mergedToolCalls.Count > 0,
                    failedAfterStream: false,
                    cfg.GetFallbackReply());

                finalDisplayReply = string.IsNullOrWhiteSpace(withoutAside) ? cfg.GetFallbackReply() : withoutAside;

                if (!string.IsNullOrWhiteSpace(asideText) &&
                    gameplayContext?.NearbyListener is { } listener)
                {
                    _logger.Info($"[Cerebrum][Aside] {listener.DisplayName}: {asideText}");
                    if (listener.ActorPtr != 0)
                    {
                        string capturedAside = asideText;
                        nint listenerPtr = listener.ActorPtr;
                        _dispatcher.Enqueue(() =>
                        {
                            if (!_disposed && saveGeneration == _saveGenerationProvider())
                            {
                                _gameplayHub?.WorldSpeechBubble?.ShowBubbleAboveNpc(listenerPtr, capturedAside, 5.0f);
                            }
                        });
                    }
                }

                if (devToolSummaries is { Count: > 0 })
                {
                    string toolBlock = string.Join("\n", devToolSummaries);
                    finalDisplayReply = string.IsNullOrWhiteSpace(withoutAside)
                        ? toolBlock
                        : $"{finalDisplayReply}\n{toolBlock}";
                }

                if (useMemory && !isDevMode && saveGeneration == _saveGenerationProvider())
                {
                    _memoryStore.AppendTurn(
                        npc.NpcId,
                        "Player",
                        playerMessage,
                        inGameDay,
                        npc.Settlement,
                        CoopHooks?.LocalPlayerGuid,
                        CoopHooks?.LocalPlayerDisplayName);
                    _memoryStore.AppendTurn(npc.NpcId, "Npc", finalDisplayReply, inGameDay, npc.Settlement);
                    _campaignLedger?.RecordSpokenDay(npc.NpcId, inGameDay);

                    if (CoopHooks is { LocalPlayerGuid: { } playerGuid, LocalPlayerDisplayName: { } playerDisplayName })
                    {
                        bool knowsThisPlayer = npc.KnowsPlayerName &&
                            string.Equals(npc.KnownPlayerName, playerDisplayName, StringComparison.OrdinalIgnoreCase);
                        _dossierStore.RecordKnownPlayer(npc.NpcId, playerGuid, playerDisplayName, knowsThisPlayer);
                    }

                    SyncNpcDossierSafe(npc);

                    _summarizer.TriggerBackgroundSummarization(
                        npc.NpcId,
                        npc.DisplayName,
                        inGameDay,
                        settlement: npc.Settlement,
                        cancellationToken: cancellationToken,
                        isSessionStillValid: () =>
                            !_disposed &&
                            !cancellationToken.IsCancellationRequested &&
                            saveGeneration == _saveGenerationProvider(),
                        playerGuid: CoopHooks?.LocalPlayerGuid,
                        playerName: CoopHooks?.LocalPlayerDisplayName);

                    CoopHooks?.OnDialogueMemoryWritten(npc.NpcId);
                }
                else if (!isDevMode && isEphemeralNpc)
                {
                    _logger.Info("[Cerebrum] Ephemeral NPC (npc_unknown): skipping persistent memory & dossier save.");
                    finalDisplayReply = $"{finalDisplayReply}\n{CerebrumStrings.Get(cfg.Language, "NpcNotRecognizedNote")}";
                }

                string spokenReply = finalDisplayReply;
                if (!isDevMode && saveGeneration == _saveGenerationProvider() && !cancellationToken.IsCancellationRequested)
                {
                    TriggerNpcTtsAsync(dialoguePtr, npc, spokenReply);
                }
            }
            else if (Volatile.Read(ref lastValidStreamedPreview) is { Length: > 0 } streamedOnly)
            {
                // Keep already streamed preview instead of replacing with fallback stub.
                finalDisplayReply = DialogueReplyGuard.ResolveFinalReply(
                    null,
                    streamedOnly,
                    hadToolCalls: false,
                    failedAfterStream: false,
                    cfg.GetFallbackReply());
                _logger.Warn($"[Cerebrum] LLM request #{requestId} returned empty final content after streaming; preserving streamed preview (len={finalDisplayReply.Length}).");
            }
        }
        catch (OperationCanceledException)
        {
            _logger.Info($"[Cerebrum] LLM request #{requestId} cancelled for NPC '{npc.NpcId}' after {sw.ElapsedMilliseconds}ms.");
            return;
        }
        catch (Exception ex)
        {
            _logger.Error($"[Cerebrum] LLM generation #{requestId} failed for NPC '{npc.NpcId}' after {sw.ElapsedMilliseconds}ms: {ex.Message}");
            string? preservedPreview = Volatile.Read(ref lastValidStreamedPreview);
            finalDisplayReply = DialogueReplyGuard.ResolveFinalReply(
                null,
                preservedPreview,
                hadToolCalls: false,
                failedAfterStream: !string.IsNullOrWhiteSpace(preservedPreview),
                cfg.GetFallbackReply());
            if (!string.IsNullOrWhiteSpace(preservedPreview))
            {
                _logger.Warn($"[Cerebrum] Preserving streamed preview (len={preservedPreview.Length}) after post-stream error.");
            }

            string providerLabel = cfg.IsAntigravityProvider() ? "Antigravity" : cfg.Provider.ToString();
            NotifyErrorToast(ex, cfg.Language, providerLabel);
        }
        finally
        {
            StopGeneratingAnimation();

            // Dispose our own CTS only inside the owning task's finally block.
            lock (_stateSync)
            {
                if (ReferenceEquals(_activeRequestCts, requestCts))
                {
                    _activeRequestCts = null;
                }
            }

            requestCts.Dispose();

            _dispatcher.Enqueue(() =>
            {
                try
                {
                    if (!_disposed &&
                        dialoguePtr != 0 &&
                        dialoguePtr == GetActiveDialoguePtr() &&
                        saveGeneration == _saveGenerationProvider() &&
                        requestId == Interlocked.Read(ref _activeRequestId))
                    {
                        _inputController.ApplyDialogueTextOnGameThread(dialoguePtr, finalDisplayReply, logResult: true);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn($"[Cerebrum] Failed to apply final reply to UI_Dialogue_C: {ex.Message}");
                }
                finally
                {
                    if (requestId == Interlocked.Read(ref _activeRequestId))
                    {
                        _inputController.SetBusy(false);
                        Interlocked.Exchange(ref _isGenerating, 0);
                        if (!_disposed &&
                            dialoguePtr != 0 &&
                            dialoguePtr == GetActiveDialoguePtr() &&
                            !_inputController.IsInputModeActive &&
                            !_buttonInjector.IsSubmenuOpen &&
                            !_buttonInjector.IsInputMenuOpen &&
                            !_isNativeCustomMenuOpen)
                        {
                            SuppressConfirmWithFallback(dialoguePtr, false);
                        }
                    }
                }
            });
        }
    }

    private async Task<(WorldContext World, ActiveGameplayContext? Context)> CaptureContextOnGameThreadAsync(
        nint dialoguePtr,
        NpcProfile npc,
        WorldContext baseWorld,
        CerebrumConfig cfg,
        CancellationToken cancellationToken)
    {
        if (_gameplayHub is null)
        {
            return (baseWorld, null);
        }

        var tcs = new TaskCompletionSource<(WorldContext World, ActiveGameplayContext? Context)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelReg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));

        _dispatcher.Enqueue(() =>
        {
            if (_disposed || cancellationToken.IsCancellationRequested || dialoguePtr != GetActiveDialoguePtr())
            {
                tcs.TrySetResult((baseWorld, null));
                return;
            }

            try
            {
                WorldContext liveWorld = _gameplayHub.BuildLiveWorldContext(baseWorld);
                if (_campaignLedger is null)
                {
                    tcs.TrySetResult((liveWorld, null));
                    return;
                }

                double inGameDay = GameDayCalculator.ComputeInGameDay(liveWorld);
                string? pendingHail = !IsEphemeralNpcId(npc.NpcId) ? _campaignLedger.ConsumePendingHail(npc.NpcId) : null;

                bool useEnvCache;
                VillageConditionContext? cachedVillage;
                NearbyListenerContext? cachedListener;
                string? cachedNearbySummary;
                lock (_stateSync)
                {
                    useEnvCache = _hasCachedContext && _cachedContextDialoguePtr == dialoguePtr;
                    cachedVillage = _cachedVillageCtx;
                    cachedListener = _cachedListenerCtx;
                    cachedNearbySummary = _cachedNearbyNpcsSummary;
                }

                ActiveGameplayContext captured = _gameplayHub.CaptureGameplayContext(
                    npc,
                    _campaignLedger,
                    inGameDay,
                    cfg,
                    pendingHail,
                    _dossierStore,
                    useEnvCache,
                    cachedVillage,
                    cachedListener,
                    cachedNearbySummary);

                if (!useEnvCache)
                {
                    lock (_stateSync)
                    {
                        if (_activeDialoguePtr == dialoguePtr)
                        {
                            _cachedContextDialoguePtr = dialoguePtr;
                            _cachedVillageCtx = captured.Village;
                            _cachedListenerCtx = captured.NearbyListener;
                            _cachedNearbyNpcsSummary = captured.NearbyNpcsSummary;
                            _hasCachedContext = true;
                        }
                    }
                }

                tcs.TrySetResult((liveWorld, captured));
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][Perf] Async context capture failed: {ex.Message}");
                tcs.TrySetResult((baseWorld, null));
            }
        });

        Task completed = await Task.WhenAny(tcs.Task, Task.Delay(ContextCaptureTimeoutMs, cancellationToken)).ConfigureAwait(false);
        if (ReferenceEquals(completed, tcs.Task))
        {
            return await tcs.Task.ConfigureAwait(false);
        }

        _logger.Warn($"[Cerebrum][Perf] Game-thread context capture timed out after {ContextCaptureTimeoutMs}ms; proceeding with base world.");
        return (baseWorld, null);
    }

    private void ResetDialogueContextCacheLocked()
    {
        _cachedContextDialoguePtr = 0;
        _hasCachedContext = false;
        _cachedVillageCtx = null;
        _cachedListenerCtx = null;
        _cachedNearbyNpcsSummary = null;
    }

    private void OnInputModeChanged(nint dialoguePtr, bool isActive)
    {
        if (_disposed || dialoguePtr == 0)
        {
            return;
        }

        if (!isActive)
        {
            ArmPostSubmitVanillaClickBlock();
        }

        _dispatcher.Enqueue(() =>
        {
            if (_disposed || dialoguePtr != GetActiveDialoguePtr())
            {
                return;
            }

            if (isActive)
            {
                SuppressConfirmWithFallback(dialoguePtr, true);
            }
            else if (Volatile.Read(ref _isGenerating) == 0 &&
                     !_buttonInjector.IsSubmenuOpen &&
                     !_buttonInjector.IsInputMenuOpen &&
                     !_isNativeCustomMenuOpen)
            {
                SuppressConfirmWithFallback(dialoguePtr, false);
            }
        });
    }

    private void InjectTopMenuButton(nint dialoguePtr, string? language)
    {
        if (dialoguePtr == 0)
        {
            return;
        }

        string label = CerebrumStrings.Get(language, "MenuButtonLabel");
        if (_gameplayHub?.DialogueUi is { } ui &&
            ui.InjectTopDialogueButton(dialoguePtr, "pc_menu", label, OnNativeTopMenuSelected))
        {
            _usingNativeDialogueUi = true;
            return;
        }

        _usingNativeDialogueUi = false;
        _buttonInjector.EnsurePcDialogueButtonAtTop(dialoguePtr, _logger, language);
    }

    private void OnNativeTopMenuSelected(nint dialoguePtr)
    {
        if (_disposed || dialoguePtr == 0 || dialoguePtr != GetActiveDialoguePtr())
        {
            return;
        }

        ArmPostSubmitVanillaClickBlock();
        SuppressConfirmWithFallback(dialoguePtr, true);
        RefreshNpcProfileIfNeeded(dialoguePtr);
        OpenNativeSubmenu(dialoguePtr);
    }

    private void OpenNativeSubmenu(nint dialoguePtr)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        string lang = cfg.Language;

        if (_usingNativeDialogueUi && _gameplayHub?.DialogueUi is { } ui)
        {
            var itemsList = new List<CustomDialogueMenuItem>(3)
            {
                new("pc_dialog", CerebrumStrings.Get(lang, "DialogButtonLabel"), OnNativeDialogSelected, IsInteractive: true)
            };
            if (cfg.EnableDevMode)
            {
                itemsList.Add(new("pc_dev", CerebrumStrings.Get(lang, "DevDialogButtonLabel"), OnNativeDevDialogSelected, IsInteractive: true));
            }
            itemsList.Add(new("pc_back", CerebrumStrings.Get(lang, "BackButtonLabel"), OnNativeBackSelected, IsInteractive: true));

            _isNativeCustomMenuOpen = true;
            if (ui.ShowCustomDialogueOptions(dialoguePtr, itemsList.ToArray()))
            {
                SuppressConfirmWithFallback(dialoguePtr, true);
                return;
            }
        }

        _isNativeCustomMenuOpen = false;
        _buttonInjector.OpenSubmenu(dialoguePtr, _logger, lang, cfg.EnableDevMode);
    }

    private void OpenNativeInputMenu(nint dialoguePtr)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        string lang = cfg.Language;

        if (_usingNativeDialogueUi && _gameplayHub?.DialogueUi is { } ui)
        {
            var items = new CustomDialogueMenuItem[]
            {
                new("pc_input_prompt", CerebrumStrings.Get(lang, "InputPromptPlaceholderButton"), OnNativeInputPromptSelected, IsInteractive: false),
                new("pc_back", CerebrumStrings.Get(lang, "BackButtonLabel"), OnNativeBackSelected, IsInteractive: true)
            };

            _isNativeCustomMenuOpen = true;
            if (ui.ShowCustomDialogueOptions(dialoguePtr, items))
            {
                SuppressConfirmWithFallback(dialoguePtr, true);
                return;
            }
        }

        _isNativeCustomMenuOpen = false;
        _buttonInjector.OpenInputMenu(dialoguePtr, _logger, lang);
    }

    private void OnNativeDialogSelected(nint dialoguePtr)
    {
        if (_disposed || dialoguePtr == 0 || dialoguePtr != GetActiveDialoguePtr())
        {
            return;
        }

        CerebrumConfig cfg = _configSnapshotProvider();
        ArmPostSubmitVanillaClickBlock();
        _isDevDialogueMode = false;
        _logger.Info($"[Cerebrum] [PC] - Dialogue clicked (native UI)! (dialogue=0x{dialoguePtr:X})");
        OpenNativeInputMenu(dialoguePtr);
        SuppressConfirmWithFallback(dialoguePtr, true);
        RefreshNpcProfileIfNeeded(dialoguePtr);
        _inputController.Language = cfg.Language;
        _inputController.IsDevModePrefix = false;
        _inputController.EnterInputMode();
    }

    private void OnNativeDevDialogSelected(nint dialoguePtr)
    {
        if (_disposed || dialoguePtr == 0 || dialoguePtr != GetActiveDialoguePtr())
        {
            return;
        }

        CerebrumConfig cfg = _configSnapshotProvider();
        ArmPostSubmitVanillaClickBlock();
        _isDevDialogueMode = true;
        _logger.Info($"[Cerebrum] [PC - DEV] - Dialogue clicked (native UI)! (dialogue=0x{dialoguePtr:X})");
        OpenNativeInputMenu(dialoguePtr);
        SuppressConfirmWithFallback(dialoguePtr, true);
        RefreshNpcProfileIfNeeded(dialoguePtr);
        _inputController.Language = cfg.Language;
        _inputController.IsDevModePrefix = true;
        _inputController.EnterInputMode();
        _inputController.FlushDialogueText(dialoguePtr, CerebrumStrings.Get(cfg.Language, "DevModeEntered"));
    }

    private void OnNativeInputPromptSelected(nint dialoguePtr)
    {
        if (_disposed || dialoguePtr == 0 || dialoguePtr != GetActiveDialoguePtr())
        {
            return;
        }

        ArmPostSubmitVanillaClickBlock();
        if (!_inputController.IsInputModeActive && Volatile.Read(ref _isGenerating) == 0)
        {
            _inputController.Language = _configSnapshotProvider().Language;
            _inputController.EnterInputMode();
        }
    }

    private void OnNativeBackSelected(nint dialoguePtr)
    {
        if (_disposed || dialoguePtr == 0 || dialoguePtr != GetActiveDialoguePtr())
        {
            return;
        }

        CerebrumConfig cfg = _configSnapshotProvider();
        ArmPostSubmitVanillaClickBlock();
        _isDevDialogueMode = false;
        _inputController.IsDevModePrefix = false;
        _logger.Info($"[Cerebrum] Submenu Back clicked (native UI)! (dialogue=0x{dialoguePtr:X})");
        _inputController.ExitInputModeSilently();
        RestoreNativeDialogueOptions(dialoguePtr, cfg.Language);
    }

    private void RestoreNativeDialogueOptions(nint dialoguePtr, string? language)
    {
        _isNativeCustomMenuOpen = false;
        if (_usingNativeDialogueUi && _gameplayHub?.DialogueUi is { } ui &&
            ui.RestoreVanillaDialogueOptions(dialoguePtr))
        {
            SuppressConfirmWithFallback(dialoguePtr, false);
            return;
        }

        _buttonInjector.CloseSubmenu(dialoguePtr, _logger, language);
        SuppressConfirmWithFallback(dialoguePtr, false);
    }

    private void SuppressConfirmWithFallback(nint dialoguePtr, bool suppress)
    {
        if (dialoguePtr == 0)
        {
            return;
        }

        if (_gameplayHub?.DialogueUi is { } ui && ui.SuppressVanillaConfirm(dialoguePtr, suppress))
        {
            return;
        }

        SetDialogueConfirmBlocked(dialoguePtr, suppress);
    }

    private void OnNpcCardTogglePressed(nint dialoguePtr)
    {
        if (_disposed || dialoguePtr == 0 || dialoguePtr != GetActiveDialoguePtr())
        {
            return;
        }

        if (_isNpcCardVisible)
        {
            _isNpcCardVisible = false;
            _overlay?.DismissToast("cerebrum_npc_card");
            return;
        }

        CerebrumConfig cfg = _configSnapshotProvider();
        string lang = cfg.Language;

        _dispatcher.Enqueue(() =>
        {
            if (_disposed || dialoguePtr != GetActiveDialoguePtr())
            {
                return;
            }

            var dlg = new UObject(dialoguePtr);
            if (!dlg.IsValid || (!_usingNativeDialogueUi && _buttonInjector.PcButtonPtr == 0))
            {
                return;
            }

            if (_gameplayHub?.Npc is not null && _gameplayHub.Npc.GetFromDialogue(dialoguePtr) is null)
            {
                return;
            }

            NpcProfile npc;
            lock (_stateSync)
            {
                npc = _activeNpc;
            }

            NpcProfile liveNpc = _gameplayHub is not null
                ? _gameplayHub.EnrichNpcProfile(npc, dialoguePtr)
                : npc;
            liveNpc = EnrichNpcWithDossier(liveNpc);

            string title = CerebrumStrings.Get(lang, "NpcCardTitle");
            string tier = string.IsNullOrWhiteSpace(liveNpc.RelationshipTier)
                ? NpcDossierStore.ComputeRelationshipTier(liveNpc.Affection, 0)
                : liveNpc.RelationshipTier;

            var lines = new List<string>(6)
            {
                $"{liveNpc.DisplayName} ({liveNpc.RoleOrOccupation}) — {tier}",
                $"Affection: {liveNpc.Affection} | Mood: {liveNpc.Mood}" + (liveNpc.Age.HasValue ? $" | Age: {liveNpc.Age.Value}" : string.Empty)
            };

            if (liveNpc.Skills is { Count: > 0 })
            {
                string skillsLabel = CerebrumStrings.Get(lang, "NpcCardSkills");
                string skillsText = string.Join(", ", liveNpc.Skills.OrderByDescending(k => k.Value).Take(6).Select(k => $"{k.Key}:{k.Value}"));
                lines.Add($"{skillsLabel}: {skillsText}");
            }

            if (!IsEphemeralNpcId(liveNpc.NpcId) && _isMemoryHealthyProvider())
            {
                IReadOnlyList<DialogueTurnRecord> recent = _memoryStore.GetRecentTurns(liveNpc.NpcId, 3);
                if (recent.Count > 0)
                {
                    foreach (DialogueTurnRecord turn in recent)
                    {
                        string speaker = string.Equals(turn.SpeakerType, "Player", StringComparison.OrdinalIgnoreCase)
                            ? CerebrumStrings.Get(lang, "InputPrefix").TrimEnd(':', ' ')
                            : liveNpc.DisplayName;
                        string snippet = turn.MessageText.Length > 60
                            ? turn.MessageText[..57] + "..."
                            : turn.MessageText;
                        lines.Add($"{speaker}: {snippet}");
                    }
                }
                else
                {
                    lines.Add(CerebrumStrings.Get(lang, "NpcCardNoHistory"));
                }
            }

            string body = string.Join("\n", lines);
            if (_overlay is not null)
            {
                _isNpcCardVisible = true;
                _overlay.ShowOrUpdateToast("cerebrum_npc_card", $"{title}\n{body}", OverlayToastSeverity.Info, 12f);
                _logger.Info($"[Cerebrum][NpcCard] Displayed overlay card for '{liveNpc.DisplayName}'.");
                return;
            }

            _inputController.FlushDialogueText(dialoguePtr, $"{title}: {string.Join(" | ", lines)}");
        });
    }

    private void ArmPostSubmitVanillaClickBlock()
    {
        Interlocked.Exchange(ref _blockVanillaClicksUntilTicks, Environment.TickCount64 + PostSubmitClickBlockMs);
    }

    private bool IsPostSubmitVanillaClickBlocked() =>
        Environment.TickCount64 < Interlocked.Read(ref _blockVanillaClicksUntilTicks);

    private static void SetDialogueConfirmBlocked(nint dialoguePtr, bool blocked)
    {
        if (dialoguePtr == 0)
        {
            return;
        }

        try
        {
            var dialogue = new UObject(dialoguePtr);
            if (dialogue.IsValid)
            {
                dialogue.TrySetProperty(UeCompatibility.PropIsConfirmBlocked, blocked);
            }
        }
        catch
        {
            // Ignore if widget property differs.
        }
    }

    private void OnPushToTalkPressed(nint dialoguePtr)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        bool useGeminiLive = cfg.IsDirectGeminiLiveInputEnabled && !string.IsNullOrWhiteSpace(cfg.ResolveGeminiLiveApiKey());
        if (_disposed || !cfg.EnableAiDialogue || _micRecorder == null || (!useGeminiLive && (!cfg.IsWhisperSttInputEnabled || _sttClient == null)))
        {
            return;
        }

        if (dialoguePtr == 0 || dialoguePtr != GetActiveDialoguePtr())
        {
            return;
        }

        _logger.Info(
            $"[Cerebrum][STT] Key V pressed (PTT start) in dialogue 0x{dialoguePtr:X}, deviceIndex={cfg.SttMicrophoneDeviceIndex}.");

        lock (_stateSync)
        {
            CancelCtsOnlyLocked(ref _activeTtsCts);
            CancelCtsOnlyLocked(ref _activeSttCts);
        }

        _audioPlayback?.Stop();

        if (_micRecorder.StartRecording(cfg.SttMicrophoneDeviceIndex))
        {
            _inputController.FlushDialogueText(dialoguePtr, CerebrumStrings.Get(cfg.Language, "VoiceInputStatus"));
        }
        else
        {
            _logger.Warn($"[Cerebrum][STT] Failed to open microphone (deviceIndex={cfg.SttMicrophoneDeviceIndex}).");
            _inputController.FlushDialogueText(dialoguePtr, CerebrumStrings.Get(cfg.Language, "MicErrorStatus"));
        }
    }

    private void OnPushToTalkReleased(nint dialoguePtr)
    {
        if (_disposed || _micRecorder == null)
        {
            return;
        }

        _logger.Info($"[Cerebrum][STT] Key V released (PTT stop) in dialogue 0x{dialoguePtr:X}.");

        byte[]? wav = _micRecorder.StopAndBuildWav();
        if (dialoguePtr == 0 || dialoguePtr != GetActiveDialoguePtr())
        {
            return;
        }

        CerebrumConfig cfg = _configSnapshotProvider();
        bool useGeminiLive = cfg.IsDirectGeminiLiveInputEnabled && !string.IsNullOrWhiteSpace(cfg.ResolveGeminiLiveApiKey());
        if (!useGeminiLive && _sttClient == null)
        {
            return;
        }

        if (wav == null || wav.Length <= 44)
        {
            _inputController.FlushDialogueText(dialoguePtr, CerebrumStrings.Get(cfg.Language, "NoVoiceRecorded"));
            return;
        }

        CancellationTokenSource sttCts;
        long saveGen = _saveGenerationProvider();
        NpcProfile? activeNpc;
        lock (_stateSync)
        {
            if (_disposed)
            {
                return;
            }

            activeNpc = _activeNpc;
            try
            {
                sttCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionTokenProvider());
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            CancelCtsOnlyLocked(ref _activeSttCts);
            _activeSttCts = sttCts;
        }

        if (useGeminiLive && activeNpc != null)
        {
            RunGeminiLiveVoiceTurn(dialoguePtr, activeNpc, wav, cfg, saveGen, sttCts);
            return;
        }

        _inputController.FlushDialogueText(dialoguePtr, CerebrumStrings.Get(cfg.Language, "RecognizingSpeech"));

        TrackBackgroundTask(async () =>
        {
            CancellationToken sttCt = sttCts.Token;
            try
            {
                string? recognized = await _sttClient!.TranscribeWavAsync(wav, cfg.Language, sttCt).ConfigureAwait(false);
                if (sttCt.IsCancellationRequested || _disposed || dialoguePtr != GetActiveDialoguePtr() || saveGen != _saveGenerationProvider())
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(recognized))
                {
                    _logger.Info($"[Cerebrum][STT] Recognized speech (len={recognized.Length}).");
                    _dispatcher.Enqueue(() =>
                    {
                        if (!_disposed && dialoguePtr == GetActiveDialoguePtr() && saveGen == _saveGenerationProvider())
                        {
                            _inputController.EnterInputModeWithText(recognized);
                        }
                    });
                }
                else
                {
                    _logger.Info("[Cerebrum][STT] Whisper returned empty transcription.");
                    _inputController.FlushDialogueText(dialoguePtr, CerebrumStrings.Get(cfg.Language, "SpeechNotRecognized"));
                }
            }
            catch (OperationCanceledException)
            {
                _logger.Debug("[Cerebrum][STT] Transcription cancelled.");
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][STT] Transcription failed: {ex.Message}");
                NotifyErrorToast(ex, cfg.Language, "STT");
                if (!_disposed && !sttCt.IsCancellationRequested)
                {
                    _inputController.FlushDialogueText(dialoguePtr, CerebrumStrings.Get(cfg.Language, "SttServerError"));
                }
            }
            finally
            {
                lock (_stateSync)
                {
                    if (ReferenceEquals(_activeSttCts, sttCts))
                    {
                        _activeSttCts = null;
                    }
                }

                sttCts.Dispose();
            }
        });
    }

    private void RunGeminiLiveVoiceTurn(
        nint dialoguePtr,
        NpcProfile npc,
        byte[] wav,
        CerebrumConfig cfg,
        long saveGen,
        CancellationTokenSource sttCts)
    {
        _inputController.FlushDialogueText(dialoguePtr, CerebrumStrings.Get(cfg.Language, "RecognizingSpeech"));

        TrackBackgroundTask(async () =>
        {
            CancellationToken ct = sttCts.Token;
            try
            {
                (WorldContext world, ActiveGameplayContext? gameplayContext) =
                    await CaptureContextOnGameThreadAsync(dialoguePtr, npc, _worldContextProvider(), cfg, ct).ConfigureAwait(false);
                double inGameDay = GameDayCalculator.ComputeInGameDay(world);
                ConversationSummary? summary = _memoryStore.GetSummary(npc.NpcId);
                IReadOnlyList<NpcMemoryFact> memories = _memoryStore.GetMemories(npc.NpcId, limit: 12);
                IReadOnlyList<DialogueTurnRecord> turns = _memoryStore.GetRecentTurns(npc.NpcId, cfg.SlidingWindowTurns);
                IReadOnlyList<VillageRumor> rumors = _rumorService.GetRelevantRumors(npc.Settlement, inGameDay, limit: 3);

                PromptPayload prompt = _promptBuilder.Build(
                    npc,
                    world,
                    summary,
                    memories,
                    turns,
                    playerMessage: "(voice input)",
                    rumors: rumors,
                    configOverride: cfg,
                    gameplayContext: gameplayContext);

                string systemPrompt = string.Join(
                    "\n\n",
                    prompt.Messages
                        .Where(m => m.Role == ChatRole.System)
                        .Select(m => m.Content));
                string voiceName = GeminiLiveClient.MapVoiceForNpc(
                    npc.NpcId,
                    npc.DisplayName,
                    npc.Gender,
                    npc.Age,
                    cfg.GeminiLiveVoiceMale,
                    cfg.GeminiLiveVoiceFemale);

                _logger.Info($"[Cerebrum][GeminiLive] Sending voice turn ({wav.Length} bytes) for npc='{npc.NpcId}' model='{cfg.GeminiLiveModel}' voice='{voiceName}'.");
                GeminiLiveTurnResult result = await _geminiLiveClient
                    .SendAudioTurnAsync(wav, systemPrompt, voiceName, cfg, ct)
                    .ConfigureAwait(false);

                if (ct.IsCancellationRequested || _disposed || dialoguePtr != GetActiveDialoguePtr() || saveGen != _saveGenerationProvider())
                {
                    return;
                }

                string rawOutput = result.OutputTranscript?.Trim() ?? string.Empty;
                ParsedAssistantReply parsed = ToolCallParser.Parse(rawOutput);
                string cleaned = DialoguePromptBuilder.StripMemoryRecallMarkers(parsed.VisibleText);
                string visibleText = DialoguePromptBuilder.ExtractAsideRemark(cleaned, out _, out _);
                string spokenText = string.IsNullOrWhiteSpace(visibleText)
                    ? cfg.GetFallbackReply()
                    : visibleText.Trim();

                _inputController.FlushDialogueText(dialoguePtr, spokenText);

                if (result.OutputWavBytes is { Length: > 44 } outWav)
                {
                    if (_spatialVoice is { IsAvailable: true } && npc.ActorPtr != 0)
                    {
                        _spatialVoice.PlayWavForNpc(npc.ActorPtr, outWav, externalCt: ct);
                    }
                    else
                    {
                        _audioPlayback?.PlayWav(outWav);
                    }
                }

                if (parsed.ToolCalls.Count > 0)
                {
                    foreach (ToolCallRequest tc in parsed.ToolCalls)
                    {
                        if (tc.RequiresConfirmation)
                        {
                            continue;
                        }

                        ToolExecutionResult execRes = await _actionExecutor.ExecuteAsync(
                            dialoguePtr,
                            npc,
                            tc,
                            UpdateActiveNpcPlayerName,
                            UpdateActiveNpcIntProperty).ConfigureAwait(false);
                        _logger.Info($"[Cerebrum][GeminiLive][Tool] Executed '{tc.Name}': success={execRes.Success}, msg='{execRes.Message}'.");
                    }
                }

                if (_isMemoryHealthyProvider())
                {
                    string playerText = string.IsNullOrWhiteSpace(result.InputTranscript) ? "(voice message)" : result.InputTranscript.Trim();
                    _memoryStore.AppendTurn(npc.NpcId, "Player", playerText, inGameDay, npc.Settlement, CoopHooks?.LocalPlayerGuid, CoopHooks?.LocalPlayerDisplayName);
                    _memoryStore.AppendTurn(npc.NpcId, "Npc", spokenText, inGameDay, npc.Settlement);
                    _campaignLedger?.RecordSpokenDay(npc.NpcId, inGameDay);
                    if (_dossierStore.IsInitialized && CoopHooks?.LocalPlayerGuid is { Length: > 0 } pGuid)
                    {
                        _dossierStore.RecordKnownPlayer(npc.NpcId, pGuid, CoopHooks.LocalPlayerDisplayName ?? "Player", npc.KnowsPlayerName);
                    }
                    CoopHooks?.OnDialogueMemoryWritten(npc.NpcId);
                    _summarizer.TriggerBackgroundSummarization(
                        npc.NpcId,
                        npc.DisplayName,
                        inGameDay,
                        settlement: npc.Settlement,
                        cancellationToken: ct,
                        isSessionStillValid: () =>
                            !_disposed &&
                            !ct.IsCancellationRequested &&
                            saveGen == _saveGenerationProvider(),
                        playerGuid: CoopHooks?.LocalPlayerGuid,
                        playerName: CoopHooks?.LocalPlayerDisplayName);
                }

                _logger.Info($"[Cerebrum][GeminiLive] Voice turn complete (inLen={result.InputTranscript?.Length ?? 0}, outLen={spokenText.Length}, wavBytes={result.OutputWavBytes?.Length ?? 0}).");
            }
            catch (OperationCanceledException)
            {
                _logger.Debug("[Cerebrum][GeminiLive] Voice turn cancelled.");
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][GeminiLive] Voice turn failed: {ex.Message}");
                NotifyErrorToast(ex, cfg.Language, "Gemini Live");
                if (!_disposed && !ct.IsCancellationRequested)
                {
                    _inputController.FlushDialogueText(dialoguePtr, CerebrumStrings.Get(cfg.Language, "SttServerError"));
                }
            }
            finally
            {
                lock (_stateSync)
                {
                    if (ReferenceEquals(_activeSttCts, sttCts))
                    {
                        _activeSttCts = null;
                    }
                }

                sttCts.Dispose();
            }
        });
    }

    private void TriggerNpcTtsAsync(nint dialoguePtr, NpcProfile npc, string spokenText)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        bool useGeminiVoice = cfg.IsGeminiLiveVoiceOutputEnabled && !string.IsNullOrWhiteSpace(cfg.ResolveGeminiLiveApiKey());
        bool useHttpTts = cfg.IsHttpTtsOutputEnabled && _ttsClient != null;
        if (_disposed || (!useGeminiVoice && !useHttpTts) || _audioPlayback == null || string.IsNullOrWhiteSpace(spokenText))
        {
            return;
        }

        CancellationTokenSource ttsCts;
        long saveGen = _saveGenerationProvider();
        lock (_stateSync)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                ttsCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionTokenProvider());
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            CancelCtsOnlyLocked(ref _activeTtsCts);
            _activeTtsCts = ttsCts;
        }

        VoiceProfile voice = NpcVoiceMapper.ResolveVoice(npc, cfg);

        TrackBackgroundTask(async () =>
        {
            CancellationToken ttsCt = ttsCts.Token;
            try
            {
                byte[]? wav;
                string voiceLabel;
                if (useGeminiVoice)
                {
                    string geminiVoice = GeminiLiveClient.MapVoiceForNpc(
                        npc.NpcId,
                        npc.DisplayName,
                        npc.Gender,
                        npc.Age,
                        cfg.GeminiLiveVoiceMale,
                        cfg.GeminiLiveVoiceFemale);
                    bool ru = CerebrumStrings.IsRussian(cfg.Language);
                    string ttsInstr = ru
                        ? $"Озвучь ТОЛЬКО следующую реплику персонажа {npc.DisplayName} естественным голосом, без комментариев."
                        : $"Speak ONLY the following line as {npc.DisplayName} naturally, with no extra commentary.";
                    GeminiLiveTurnResult liveRes = await _geminiLiveClient
                        .SendTextTurnAsync(spokenText, ttsInstr, geminiVoice, cfg, ttsCt)
                        .ConfigureAwait(false);
                    wav = liveRes.OutputWavBytes;
                    voiceLabel = $"gemini:{geminiVoice}";
                }
                else
                {
                    wav = await _ttsClient!.SynthesizeWavAsync(spokenText, voice, ttsCt).ConfigureAwait(false);
                    voiceLabel = $"{voice.VoiceId} ({voice.Category}, speed={voice.Speed:F2})";
                }

                if (ttsCt.IsCancellationRequested || _disposed || dialoguePtr != GetActiveDialoguePtr() || saveGen != _saveGenerationProvider())
                {
                    return;
                }

                if (wav != null && wav.Length >= 44)
                {
                    bool played = (_spatialVoice is { IsAvailable: true } && npc.ActorPtr != 0)
                        ? _spatialVoice.PlayWavForNpc(npc.ActorPtr, wav, externalCt: ttsCt)
                        : _audioPlayback.PlayWav(wav);
                    _logger.Info(
                        $"[Cerebrum][TTS] Played voice='{voiceLabel}', bytes={wav.Length}, ok={played}.");
                }
            }
            catch (OperationCanceledException)
            {
                _logger.Debug("[Cerebrum][TTS] Synthesis cancelled.");
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][TTS] Synthesis failed: {ex.Message}");
                NotifyErrorToast(ex, cfg.Language, "TTS");
            }
            finally
            {
                lock (_stateSync)
                {
                    if (ReferenceEquals(_activeTtsCts, ttsCts))
                    {
                        _activeTtsCts = null;
                    }
                }

                ttsCts.Dispose();
            }
        });
    }

    private void NotifyErrorToast(Exception ex, string? language, string? providerName)
    {
        if (_overlay is null || _disposed)
        {
            return;
        }

        try
        {
            ClassifiedLlmError classified = LlmErrorClassifier.Classify(ex, language, providerName);
            OverlayToastSeverity severity = classified.Severity >= 2
                ? OverlayToastSeverity.Error
                : OverlayToastSeverity.Warning;
            _overlay.ShowToast(classified.UserMessage, severity, 8f);
        }
        catch (Exception toastEx)
        {
            _logger.Warn($"[Cerebrum] Failed to show error toast: {toastEx.Message}");
        }
    }

    private void UpdateActiveNpcPlayerName(string knownName)
    {
        lock (_stateSync)
        {
            _activeNpc = _activeNpc with
            {
                KnowsPlayerName = true,
                KnownPlayerName = knownName
            };
        }
    }

    private void UpdateActiveNpcIntProperty(string propertyName, int newValue)
    {
        NpcProfile updated;
        lock (_stateSync)
        {
            updated = propertyName switch
            {
                UeCompatibility.PropAffection => _activeNpc with { Affection = newValue },
                UeCompatibility.PropMood => _activeNpc with { Mood = newValue },
                _ => _activeNpc
            };
            _activeNpc = updated;
        }

        if (!IsEphemeralNpcId(updated.NpcId))
        {
            SyncNpcDossierSafe(updated);
        }
    }

    private void SyncNpcDossierSafe(NpcProfile npc)
    {
        if (IsEphemeralNpcId(npc.NpcId))
        {
            return;
        }

        try
        {
            if (!_dossierStore.IsInitialized)
            {
                return;
            }

            NpcProfile latest;
            lock (_stateSync)
            {
                latest = _activeNpc.NpcId == npc.NpcId ? _activeNpc : npc;
            }

            _dossierStore.UpdateProfileMetadata(latest);
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum] Failed to sync NPC dossier for '{npc.NpcId}': {ex.Message}");
        }
    }

    private void StartGeneratingAnimation(nint dialoguePtr)
    {
        StopGeneratingAnimation();

        lock (_stateSync)
        {
            if (_disposed || dialoguePtr == 0 || dialoguePtr != _activeDialoguePtr)
            {
                return;
            }

            string baseText = CerebrumStrings.Get(_configSnapshotProvider().Language, "GeneratingBase");
            string[] frames =
            [
                $"[{baseText}...]",
                $"[{baseText}..]",
                $"[{baseText}.]",
                $"[{baseText}..]"
            ];

            _generatingAnimFrameIndex = 0;
            _inputController.FlushDialogueText(dialoguePtr, frames[0], logResult: false);

            _generatingAnimTimer = new Timer(
                _ =>
                {
                    if (_disposed || dialoguePtr != GetActiveDialoguePtr() || Volatile.Read(ref _isGenerating) == 0)
                    {
                        StopGeneratingAnimation();
                        return;
                    }

                    int idx = (int)((uint)Interlocked.Increment(ref _generatingAnimFrameIndex) % (uint)frames.Length);
                    _inputController.FlushDialogueText(dialoguePtr, frames[idx], logResult: false);
                },
                state: null,
                dueTime: GeneratingAnimationIntervalMs,
                period: GeneratingAnimationIntervalMs);
        }
    }

    private void StopGeneratingAnimation()
    {
        lock (_stateSync)
        {
            StopGeneratingAnimationLocked();
        }
    }

    private void StopGeneratingAnimationLocked()
    {
        if (_generatingAnimTimer != null)
        {
            try
            {
                _generatingAnimTimer.Dispose();
            }
            catch
            {
                // Ignore timer dispose errors.
            }

            _generatingAnimTimer = null;
        }
    }

    private static bool IsEphemeralNpcId(string? npcId) =>
        string.IsNullOrWhiteSpace(npcId) ||
        string.Equals(npcId.Trim(), "npc_unknown", StringComparison.OrdinalIgnoreCase);

    private static string SafeGetFullName(UObject obj)
    {
        try
        {
            return obj.IsValid ? obj.GetFullName() : "<invalid>";
        }
        catch
        {
            return "<error>";
        }
    }

    private nint GetActiveDialoguePtr()
    {
        lock (_stateSync)
        {
            return _activeDialoguePtr;
        }
    }

    private void CancelActiveRequestsLocked()
    {
        StopGeneratingAnimationLocked();
        Interlocked.Increment(ref _activeRequestId);
        Interlocked.Exchange(ref _isGenerating, 0);
        CancelCtsOnlyLocked(ref _activeRequestCts);
        CancelCtsOnlyLocked(ref _activeTtsCts);
        CancelCtsOnlyLocked(ref _activeSttCts);
    }

    private void TrackBackgroundTask(Func<Task> taskFactory)
    {
        long taskId = Interlocked.Increment(ref _nextBackgroundTaskId);
        Task task;
        try
        {
            task = Task.Run(taskFactory);
        }
        catch
        {
            return;
        }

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

    private bool DrainBackgroundTasks(int timeoutMs)
    {
        Task[] pending = _backgroundTasks.Values.Where(t => !t.IsCompleted).ToArray();
        if (pending.Length == 0)
        {
            return true;
        }

        try
        {
            return Task.WaitAll(pending, timeoutMs);
        }
        catch
        {
            return _backgroundTasks.Values.All(t => t.IsCompleted);
        }
    }

    private static void CancelCtsOnlyLocked(ref CancellationTokenSource? cts)
    {
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancellation exceptions.
            }

            cts = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _inputController.MessageSubmitted -= OnFreeTextSubmitted;
        _inputController.PushToTalkPressed -= OnPushToTalkPressed;
        _inputController.PushToTalkReleased -= OnPushToTalkReleased;
        _inputController.InputModeChanged -= OnInputModeChanged;
        _inputController.NpcCardTogglePressed -= OnNpcCardTogglePressed;

        lock (_stateSync)
        {
            _activeDialoguePtr = 0;
            CancelActiveRequestsLocked();
        }

        DrainBackgroundTasks(DisposeWaitTimeoutMs);

        _audioPlayback?.Stop();
        _micRecorder?.StopAndBuildWav();
        _inputController.SetBusy(false);
        _buttonInjector.Reset();

        _constructHook?.Dispose();
        _destructHook?.Dispose();
        _mouseSelectReplyHook?.Dispose();
        _replyClickedHook?.Dispose();
        _replyHoveredHook?.Dispose();
    }
}
