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
using Cerebrum.Core.Coop;
using Cerebrum.Mod.Gameplay;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Game;
using Longhouse.Patching;

namespace Cerebrum.Mod;

/// <summary>
/// Longhouse entry point for Project Cerebrum.
/// Loads configuration, initializes dedicated file logging, registers localized MCM settings,
/// tracks world/save lifecycle events with isolated session tokens, and wires the dialogue bridge.
/// </summary>
public sealed class CerebrumModEntry : ModBase
{
    private static readonly LlmProviderPreset[] OrderedProviderPresets =
        Enum.GetValues<LlmProviderPreset>();

    private static readonly IReadOnlyList<string> ProviderDropdownOptions =
        OrderedProviderPresets
            .Select(p => CerebrumConfig.GetPreset(p).DisplayName)
            .ToArray();

    private static readonly IReadOnlyList<string> LanguageDropdownOptions =
    [
        "en",
        "ru",
        "de",
        "fr",
        "es",
        "pl",
        "pt-br",
        "it",
        "cs",
        "uk",
        "tr",
        "hu",
        "nl",
        "sv",
        "ja",
        "ko",
        "zh-cn",
        "zh-tw"
    ];

    private readonly object _worldSync = new();
    private readonly object _memorySync = new();
    private readonly object _promptsSync = new();
    private readonly object _configSync = new();
    private readonly object _sessionSync = new();

    private CerebrumFileLogger? _fileLogger;
    private ILogger Log => (ILogger?)_fileLogger ?? Logger;

    private CerebrumConfig _config = new();
    private string _configFilePath = string.Empty;
    private string _promptsFilePath = string.Empty;
    private PromptTemplates _promptTemplates = PromptTemplates.CreateDefault();
    private DateTime _promptsLastWriteUtc = DateTime.MinValue;
    private LlmProviderPreset _selectedProvider = LlmProviderPreset.Ollama;
    private WorldContext _worldContext = new(MemoryPathResolver.DefaultSaveSlotId, "Spring", 1, 1);

    private CancellationTokenSource _sessionCts = new();
    private long _saveGeneration;
    private string? _lastHealthySaveSlotId;
    private volatile bool _memoryHealthy;
    private volatile bool _pendingNewCampaign;
    private DateTime _lastNewCampaignStartedUtc = DateTime.MinValue;
    private string? _pendingOnboardingCampaignDir;
    private int _onboardingShownThisSession;
    private int _emoteCapabilitiesDumped;

    private CampaignSessionTracker? _campaignTracker;
    private JsonMemoryStore? _memoryStore;
    private NpcDossierStore? _dossierStore;
    private CampaignLedger? _campaignLedger;
    private RumorService? _rumorService;
    private ILlmClient? _llmClient;
    private DialoguePromptBuilder? _promptBuilder;
    private MemorySummarizer? _summarizer;
    private DailyChatterGenerator? _chatterGenerator;
    private AmbientChatterBridge? _ambientChatterBridge;
    private LonghouseGameplayHub? _gameplayHub;
    private CompanionAndWorldController? _companionController;
    private VanillaActionExecutor? _actionExecutor;
    private LocalHttpTtsClient? _ttsClient;
    private WhisperHttpSttClient? _sttClient;
    private AudioPlaybackService? _audioPlayback;
    private SpatialVoiceService? _spatialVoice;
    private GroupDialogueManager? _groupDialogueManager;
    private IOverlayNotificationService? _overlayNotifications;
    private MicrophoneRecorder? _micRecorder;
    private NpcContextExtractor? _npcExtractor;
    private FreeTextInputController? _inputController;
    private DialogueBridge? _dialogueBridge;

    private IDisposable? _seasonChangedSub;
    private IDisposable? _dayChangedSub;
    private IDisposable? _saveLoadedSub;
    private IDisposable? _saveSavingSub;
    private IDisposable? _playerSpawnedSub;
    private IDisposable? _newCampaignSub;
    private IDisposable? _mgmtFoodHook;
    private IDisposable? _mgmtWaterHook;
    private IDisposable? _mgmtWoodHook;
    private PlayerIdentityStore? _identityStore;
    private CoopSyncService? _coopSync;

    public override void OnLoad(IModContext context)
    {
        base.OnLoad(context);

        _fileLogger = new CerebrumFileLogger(Context.ModDirectory, Logger);
        _configFilePath = Path.Combine(Context.ModDirectory, "config.json");

        lock (_configSync)
        {
            _config = CerebrumConfig.LoadOrCreate(_configFilePath);
            _fileLogger.Configure(_config.LogLevel, _config.MaxLogSizeBytes);
            _selectedProvider = ResolveInitialProviderPreset(_config);
        }

        Log.Info(
            $"[Cerebrum] Loaded v{Context.Manifest.Version}. " +
            $"LogFile='{_fileLogger.LogFilePath}', Provider={_selectedProvider}, Language='{_config.Language}', " +
            $"Model='{_config.Model}', Endpoint='{_config.ResolveChatCompletionsUrl()}', Streaming={_config.EnableStreaming}.");
    }

    public override void OnInitialize()
    {
        InitializeWorldContextFromLifecycle();
        RegisterModSettings();
        SubscribeLifecycleEvents();

        _campaignTracker = new CampaignSessionTracker(Path.Combine(Context.ModDirectory, MemoryPathResolver.SavesDirectoryName));
        _memoryStore = new JsonMemoryStore();
        _dossierStore = new NpcDossierStore();
        _campaignLedger = new CampaignLedger();

        string initialCampaignId = GetWorldContext().SaveSlotId;
        if (Context.Services.GetService(typeof(ISaveSessionService)) is ISaveSessionService saveSession &&
            (!string.IsNullOrWhiteSpace(saveSession.ActiveSaveSlotName) || !string.IsNullOrWhiteSpace(saveSession.LastTouchedSaveFilePath)))
        {
            initialCampaignId = saveSession.IsNewCampaignSession
                ? _campaignTracker.CreateNewCampaign()
                : _campaignTracker.ResolveForLoadedSlot(saveSession.ActiveSaveSlotName, saveSession.LastTouchedSaveFilePath);
            lock (_worldSync)
            {
                _worldContext = _worldContext with { SaveSlotId = initialCampaignId };
            }
        }

        SwitchMemoryDatabase(initialCampaignId);
        _rumorService = new RumorService(_memoryStore, msg => Log.Info($"[Cerebrum][Rumor] {msg}"));
        _gameplayHub = new LonghouseGameplayHub(Context.Services, Log);
        var rawOverlay = Context.Services.GetService(typeof(IOverlayNotificationService)) as IOverlayNotificationService;
        var audioService = Context.Services.GetService(typeof(IAudioService)) as IAudioService;
        var gameDispatcher = Context.Services.GetService(typeof(IGameThreadDispatcher)) as IGameThreadDispatcher;
        _overlayNotifications = new ChatRoutingOverlayService(rawOverlay, _gameplayHub.GameChat, gameDispatcher, GetConfigSnapshot);
        _spatialVoice = new SpatialVoiceService(audioService, _gameplayHub, Log, gameDispatcher);

        var primaryClient = new OpenAiCompatibleLlmClient(_config, configSnapshotProvider: GetConfigSnapshot);
        ILlmClient fallbackClient = new OpenAiCompatibleLlmClient(
            _config.CreateFallbackConfig(),
            configSnapshotProvider: () => GetConfigSnapshot().CreateFallbackConfig());
        _llmClient = new ResilientLlmClient(
            primaryClient,
            _config,
            fallbackClient,
            logInfo: msg => Log.Info($"[Cerebrum][LLM] {msg}"),
            logWarn: msg => Log.Warn($"[Cerebrum][LLM] {msg}"),
            configSnapshotProvider: GetConfigSnapshot);

        InitializePromptTemplates();
        _promptBuilder = new DialoguePromptBuilder(_config, GetPromptTemplates, GetConfigSnapshot);
        _summarizer = new MemorySummarizer(
            _memoryStore,
            _llmClient,
            summaryTriggerTurns: _config.SummaryTriggerTurns,
            keepRecentTurns: Math.Max(4, _config.SlidingWindowTurns / 2),
            extractMemoryFacts: true,
            logWarning: msg => Log.Warn($"[Cerebrum][Memory] {msg}"),
            summaryTriggerTurnsProvider: () => GetConfigSnapshot().SummaryTriggerTurns,
            keepRecentTurnsProvider: () => Math.Max(4, GetConfigSnapshot().SlidingWindowTurns / 2),
            languageProvider: () => GetConfigSnapshot().Language);

        _chatterGenerator = new DailyChatterGenerator(_llmClient, _config, configSnapshotProvider: GetConfigSnapshot);
        _ambientChatterBridge = new AmbientChatterBridge(_config, _chatterGenerator, _rumorService, Log, GetConfigSnapshot, GetSessionToken);
        _ttsClient = new LocalHttpTtsClient(_config, configSnapshotProvider: GetConfigSnapshot);
        _sttClient = new WhisperHttpSttClient(_config, configSnapshotProvider: GetConfigSnapshot);
        _audioPlayback = new AudioPlaybackService(Log, audioService);
        _micRecorder = new MicrophoneRecorder(Log, audioService);
        var hotkeyService = Context.Services.GetService(typeof(IHotkeyService)) as IHotkeyService;
        var textInputService = Context.Services.GetService(typeof(ITextInputService)) as ITextInputService;
        _npcExtractor = new NpcContextExtractor();
        _groupDialogueManager = new GroupDialogueManager(
            _gameplayHub,
            _llmClient,
            _memoryStore,
            _dossierStore,
            _rumorService,
            _overlayNotifications,
            _spatialVoice,
            _ttsClient,
            GetWorldContext,
            GetConfigSnapshot,
            () => _dialogueBridge?.HasActiveDialogue ?? false,
            IsMemoryHealthy,
            Log,
            Context.Services.GetService(typeof(IGameThreadDispatcher)) as IGameThreadDispatcher,
            _ambientChatterBridge,
            hotkeyService);
        _companionController = new CompanionAndWorldController(
            _gameplayHub,
            _memoryStore,
            _rumorService,
            _chatterGenerator,
            _campaignLedger,
            GetWorldContext,
            GetConfigSnapshot,
            () => _dialogueBridge?.HasActiveDialogue ?? false,
            Log);

        if (Context.Services.GetService(typeof(IGameThreadDispatcher)) is IGameThreadDispatcher dispatcher)
        {
            _actionExecutor = new VanillaActionExecutor(
                dispatcher,
                _dossierStore,
                Log,
                () => GetConfigSnapshot().Language,
                _gameplayHub,
                _campaignLedger,
                _companionController,
                _memoryStore,
                () => GameDayCalculator.ComputeInGameDay(_gameplayHub.BuildLiveWorldContext(GetWorldContext())),
                GetConfigSnapshot,
                _rumorService,
                _overlayNotifications);
            _inputController = new FreeTextInputController(dispatcher, Log, textInputService, hotkeyService)
            {
                Language = _config.Language,
                IsEnabled = _config.EnableAiDialogue,
                ToggleHotkeyVk = _config.FreeTextToggleHotkeyVk,
                IsPushToTalkEnabled = _config.EnableStt || _config.EnableGeminiLive,
                PushToTalkVk = _config.SttPushToTalkVk
            };

            _dialogueBridge = new DialogueBridge(
                Context.Manifest.Id,
                _config,
                _npcExtractor,
                _inputController,
                _promptBuilder,
                _llmClient,
                _memoryStore,
                _dossierStore,
                _rumorService,
                _summarizer,
                _actionExecutor,
                _ambientChatterBridge,
                GetWorldContext,
                GetSaveGeneration,
                GetSessionToken,
                dispatcher,
                Log,
                _ttsClient,
                _sttClient,
                _audioPlayback,
                _micRecorder,
                GetConfigSnapshot,
                IsMemoryHealthy,
                _gameplayHub,
                _campaignLedger,
                onNewGameMenuOpened: () =>
                {
                    _pendingNewCampaign = true;
                    Log.Info("[Cerebrum][Campaign] New Game menu opened; next PlayerSpawnedEvent will initialize a dedicated campaign folder.");
                },
                overlay: _overlayNotifications,
                spatialVoice: _spatialVoice);

            if (Context.Services.GetService(typeof(UFunctionHookRegistry)) is UFunctionHookRegistry hooks)
            {
                _dialogueBridge.RegisterHooks(hooks);
                RegisterManagementUiHooks(hooks);
            }
            else
            {
                Log.Warn("[Cerebrum] UFunctionHookRegistry service not available; dialogue hooks were not registered.");
            }
        }
        else
        {
            Log.Warn("[Cerebrum] IGameThreadDispatcher service not available; AI dialogue bridge disabled.");
        }

        InitializeCoop();
    }

    private void InitializeCoop()
    {
        _identityStore = new PlayerIdentityStore(Context.ModDirectory, msg => Log.Info(msg), msg => Log.Warn(msg));
        if (Context.Services.GetService(typeof(ICoopTransportService)) is not ICoopTransportService transport)
        {
            Log.Warn("[Cerebrum][Coop] ICoopTransportService not available; co-op disabled.");
            return;
        }

        if (_memoryStore is null || _dossierStore is null || _promptBuilder is null || _llmClient is null || _summarizer is null)
        {
            Log.Warn("[Cerebrum][Coop] Core services not ready; co-op disabled.");
            return;
        }

        _coopSync = new CoopSyncService(
            transport,
            Log,
            _identityStore,
            GetConfigSnapshot,
            _memoryStore,
            _dossierStore,
            _campaignLedger,
            _rumorService,
            _promptBuilder,
            _llmClient,
            _summarizer,
            _gameplayHub,
            GetWorldContext,
            () => ResolveActiveSlotName(),
            RebindCoopCampaign,
            Context.ModDirectory);

        if (_dialogueBridge != null)
        {
            _dialogueBridge.CoopHooks = _coopSync;
        }

        _coopSync.StartForCampaign();
    }

    private string? ResolveActiveSlotName()
    {
        if (Context.Services.GetService(typeof(ISaveSessionService)) is ISaveSessionService saveSession &&
            !string.IsNullOrWhiteSpace(saveSession.ActiveSaveSlotName))
        {
            return saveSession.ActiveSaveSlotName;
        }

        return GetWorldContext().SaveSlotId;
    }

    private void RebindCoopCampaign(string campaignId)
    {
        string? slotName = ResolveActiveSlotName();
        if (!string.IsNullOrWhiteSpace(slotName))
        {
            _campaignTracker?.BindSlotToCampaign(slotName!.Trim(), campaignId);
        }

        Log.Info($"[Cerebrum][Coop] Snapshot installed; rebinding local store to campaign '{campaignId}' (slot='{slotName}').");
        SwitchSessionToCampaign(campaignId);
    }

    public override void OnTick(float deltaSeconds)
    {
        _inputController?.EnsureHookInstalledThrottled();
        _companionController?.OnTick(deltaSeconds);
        _groupDialogueManager?.OnTick(deltaSeconds);
        _coopSync?.Tick(deltaSeconds);
    }

    public override void OnUnload()
    {
        Log.Info("[Cerebrum] Unloading mod and releasing resources...");

        _seasonChangedSub?.Dispose();
        _dayChangedSub?.Dispose();
        _saveLoadedSub?.Dispose();
        _saveSavingSub?.Dispose();
        _playerSpawnedSub?.Dispose();
        _seasonChangedSub = null;
        _dayChangedSub = null;
        _saveLoadedSub = null;
        _saveSavingSub = null;
        _playerSpawnedSub = null;
        _newCampaignSub?.Dispose();
        _newCampaignSub = null;
        _mgmtFoodHook?.Dispose();
        _mgmtWaterHook?.Dispose();
        _mgmtWoodHook?.Dispose();
        _mgmtFoodHook = null;
        _mgmtWaterHook = null;
        _mgmtWoodHook = null;

        lock (_sessionSync)
        {
            try
            {
                _sessionCts.Cancel();
            }
            catch
            {
                // Ignore cancellation errors.
            }
        }

        _dialogueBridge?.Dispose();
        _dialogueBridge = null;

        _coopSync?.Dispose();
        _coopSync = null;

        _inputController?.Dispose();
        _inputController = null;

        _companionController?.Dispose();
        _companionController = null;
        _groupDialogueManager?.Dispose();
        _groupDialogueManager = null;
        _overlayNotifications?.ClearBanner();
        _spatialVoice?.Dispose();
        _spatialVoice = null;
        _actionExecutor?.ClearSessionModifiers();
        _actionExecutor = null;
        _gameplayHub = null;
        _campaignLedger = null;
        _ambientChatterBridge?.Dispose();
        _ambientChatterBridge = null;

        _chatterGenerator?.Dispose();
        _chatterGenerator = null;

        _summarizer?.Dispose();
        _summarizer = null;

        _micRecorder?.Dispose();
        _micRecorder = null;

        _audioPlayback?.Dispose();
        _audioPlayback = null;

        _sttClient?.Dispose();
        _sttClient = null;

        _ttsClient?.Dispose();
        _ttsClient = null;

        _llmClient?.Dispose();
        _llmClient = null;
        _rumorService = null;
        _dossierStore = null;

        lock (_memorySync)
        {
            _memoryStore?.Dispose();
            _memoryStore = null;
        }

        lock (_sessionSync)
        {
            _sessionCts.Dispose();
        }

        _fileLogger?.Dispose();
        _fileLogger = null;
    }

    private void InitializeWorldContextFromLifecycle()
    {
        if (Context.Services.GetService(typeof(IGameLifecycleService)) is IGameLifecycleService lifecycle)
        {
            lock (_worldSync)
            {
                _worldContext = _worldContext with
                {
                    Season = lifecycle.CurrentSeason.ToString(),
                    Year = lifecycle.CurrentYear,
                    Day = lifecycle.CurrentDay
                };
            }
        }
    }

    private void RegisterModSettings()
    {
        if (Context.Services.GetService(typeof(IModSettingsService)) is not IModSettingsService settings)
        {
            return;
        }

        CerebrumConfig initialConfig = GetConfigSnapshot();
        string lang = initialConfig.Language;
        string catCore = CerebrumStrings.Get(lang, "McmCatCore");
        string catVoice = CerebrumStrings.Get(lang, "McmCatVoice");
        string catGroup = CerebrumStrings.Get(lang, "McmCatGroup");
        string catGameplay = CerebrumStrings.Get(lang, "McmCatGameplay");
        string catCoop = CerebrumStrings.Get(lang, "McmCatCoop");
        string catService = CerebrumStrings.Get(lang, "McmCatService");

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableAiDialogue",
            CerebrumStrings.Get(lang, "McmEnableAiDialogue"),
            initialConfig.EnableAiDialogue,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableAiDialogue = newValue);
                if (_inputController != null)
                {
                    _inputController.IsEnabled = newValue;
                }

                Log.Info($"[Cerebrum] MCM EnableAiDialogue = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "EnableAiDialogue", catCore, string.Empty);

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableStreaming",
            CerebrumStrings.Get(lang, "McmEnableStreaming"),
            initialConfig.EnableStreaming,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableStreaming = newValue);
                Log.Info($"[Cerebrum] MCM EnableStreaming = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "EnableStreaming", catCore, string.Empty);

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableToolCalling",
            CerebrumStrings.Get(lang, "McmEnableToolCalling"),
            initialConfig.EnableToolCalling,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableToolCalling = newValue);
                Log.Info($"[Cerebrum] MCM EnableToolCalling = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "EnableToolCalling", catGameplay, string.Empty);

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableInventoryAndCoinActions",
            CerebrumStrings.Get(lang, "McmEnableInventoryAndCoinActions"),
            initialConfig.EnableInventoryAndCoinActions,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableInventoryAndCoinActions = newValue);
                Log.Info($"[Cerebrum] MCM EnableInventoryAndCoinActions = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "EnableInventoryAndCoinActions", catGameplay, string.Empty);

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableCompanionAndMovementActions",
            CerebrumStrings.Get(lang, "McmEnableCompanionAndMovementActions"),
            initialConfig.EnableCompanionAndMovementActions,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableCompanionAndMovementActions = newValue);
                if (!newValue)
                {
                    _companionController?.StopAllActors();
                }

                Log.Info($"[Cerebrum] MCM EnableCompanionAndMovementActions = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "EnableCompanionAndMovementActions", catGameplay, string.Empty);

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableDynamicQuestsAndLoans",
            CerebrumStrings.Get(lang, "McmEnableDynamicQuestsAndLoans"),
            initialConfig.EnableDynamicQuestsAndLoans,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableDynamicQuestsAndLoans = newValue);
                Log.Info($"[Cerebrum] MCM EnableDynamicQuestsAndLoans = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "EnableDynamicQuestsAndLoans", catGameplay, string.Empty);

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableSocialAndProactiveEvents",
            CerebrumStrings.Get(lang, "McmEnableSocialAndProactiveEvents"),
            initialConfig.EnableSocialAndProactiveEvents,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableSocialAndProactiveEvents = newValue);
                Log.Info($"[Cerebrum] MCM EnableSocialAndProactiveEvents = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "EnableSocialAndProactiveEvents", catGameplay, string.Empty);

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableAmbientChatter",
            CerebrumStrings.Get(lang, "McmEnableAmbientChatter"),
            initialConfig.EnableAmbientChatter,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableAmbientChatter = newValue);
                Log.Info($"[Cerebrum] MCM EnableAmbientChatter = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "EnableAmbientChatter", catGameplay, string.Empty);

        settings.RegisterBool(
            Context.Manifest.Id,
            "RouteNotificationsToGameChat",
            CerebrumStrings.Get(lang, "McmRouteNotificationsToGameChat"),
            initialConfig.RouteNotificationsToGameChat,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.RouteNotificationsToGameChat = newValue);
                Log.Info($"[Cerebrum] MCM RouteNotificationsToGameChat = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "RouteNotificationsToGameChat", catGameplay, string.Empty);

        settings.RegisterFloat(
            Context.Manifest.Id,
            "Temperature",
            CerebrumStrings.Get(lang, "McmTemperature"),
            initialConfig.Temperature,
            min: 0.0f,
            max: 1.5f,
            step: 0.1f,
            newValue =>
            {
                float clamped = Math.Clamp(newValue, 0.0f, 1.5f);
                UpdateConfigAndSave(cfg => cfg.Temperature = clamped);
                Log.Info($"[Cerebrum] MCM Temperature = {clamped:F1}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "Temperature", catCore, string.Empty);

        settings.RegisterDropdown(
            Context.Manifest.Id,
            "Provider",
            CerebrumStrings.Get(lang, "McmProvider"),
            ProviderDropdownOptions,
            Array.IndexOf(OrderedProviderPresets, _selectedProvider) is int idx and >= 0 ? idx : 0,
            (newIndex, selectedLabel) =>
            {
                int clamped = Math.Clamp(newIndex, 0, OrderedProviderPresets.Length - 1);
                LlmProviderPreset preset = OrderedProviderPresets[clamped];
                _selectedProvider = preset;
                UpdateConfigAndSave(cfg => cfg.ApplyPreset(preset));
                CerebrumConfig snap = GetConfigSnapshot();

                Log.Info(
                    $"[Cerebrum] MCM Provider = '{selectedLabel}' ({preset}): " +
                    $"endpoint='{snap.ResolveChatCompletionsUrl()}', model='{snap.Model}'.");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "Provider", catCore, string.Empty);

        settings.RegisterString(
            Context.Manifest.Id,
            "ApiBaseUrl",
            CerebrumStrings.Get(lang, "McmApiBaseUrl"),
            initialConfig.ApiBaseUrl,
            newValue =>
            {
                string trimmed = (newValue ?? string.Empty).Trim();
                LlmProviderPreset detected = DetectProviderPreset(trimmed);
                _selectedProvider = detected;
                UpdateConfigAndSave(cfg =>
                {
                    cfg.ApiBaseUrl = trimmed;
                    cfg.Provider = detected;
                });
                CerebrumConfig snap = GetConfigSnapshot();

                Log.Info(
                    $"[Cerebrum] MCM Endpoint URL updated: provider={detected}, " +
                    $"apiBaseUrl='{snap.ApiBaseUrl}', resolved='{snap.ResolveChatCompletionsUrl()}'.");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "ApiBaseUrl", catCore, string.Empty);

        settings.RegisterString(
            Context.Manifest.Id,
            "Model",
            CerebrumStrings.Get(lang, "McmModel"),
            initialConfig.Model,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.Model = (newValue ?? string.Empty).Trim());
                CerebrumConfig snap = GetConfigSnapshot();
                Log.Info($"[Cerebrum] MCM Model updated: model='{snap.Model}'.");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "Model", catCore, string.Empty);

        settings.RegisterString(
            Context.Manifest.Id,
            "ApiKey",
            CerebrumStrings.Get(lang, "McmApiKey"),
            initialConfig.ApiKey,
            newValue =>
            {
                string trimmed = (newValue ?? string.Empty).Trim();
                UpdateConfigAndSave(cfg =>
                {
                    cfg.ApiKey = trimmed;
                    cfg.ProviderApiKeys[cfg.Provider.ToString()] = trimmed;
                });

                Log.Info(
                    $"[Cerebrum] MCM API Key updated: isSet={!string.IsNullOrEmpty(trimmed)}, " +
                    $"length={trimmed.Length}.");
            },
            isPassword: true);
        settings.SetSettingMetadata(Context.Manifest.Id, "ApiKey", catCore, string.Empty);

        int defaultLangIndex = 0;
        for (int i = 0; i < LanguageDropdownOptions.Count; i++)
        {
            if (string.Equals(LanguageDropdownOptions[i], lang, StringComparison.OrdinalIgnoreCase))
            {
                defaultLangIndex = i;
                break;
            }
        }
        settings.RegisterDropdown(
            Context.Manifest.Id,
            "Language",
            CerebrumStrings.Get(lang, "McmLanguage"),
            LanguageDropdownOptions,
            defaultLangIndex,
            (newIndex, selectedLang) =>
            {
                string normalized = selectedLang.Trim().ToLowerInvariant();
                UpdateConfigAndSave(cfg =>
                {
                    cfg.Language = normalized;
                    if (CerebrumConfig.AreDefaultFallbackReplies(cfg.FallbackReplies))
                    {
                        cfg.FallbackReplies = CerebrumConfig.CreateDefaultFallbackReplies(normalized);
                    }
                });
                if (_inputController != null)
                {
                    _inputController.Language = normalized;
                }

                _chatterGenerator?.Reset();
                string langName = DialoguePromptBuilder.ResolveLanguageDisplayName(normalized);
                string toastMsg = CerebrumStrings.IsRussian(normalized)
                    ? $"Язык диалогов NPC: {langName}. Меню MCM обновится после перезапуска игры."
                    : $"NPC dialogue language: {langName}. Restart game to refresh MCM menu labels.";
                _overlayNotifications?.ShowToast(toastMsg, OverlayToastSeverity.Info, 4.5f);
                Log.Info($"[Cerebrum] MCM Language = '{normalized}' ({langName})");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "Language", catCore, string.Empty);

        // ---- Voice & Audio (unified VoiceOutputEngine / VoiceInputEngine) ----

        string[] voiceOutOptions = { "Off", "GeminiLive", "HttpTts" };
        int voiceOutIdx = Math.Max(0, Array.FindIndex(voiceOutOptions,
            o => string.Equals(o, initialConfig.VoiceOutputEngine, StringComparison.OrdinalIgnoreCase)));
        settings.RegisterDropdown(
            Context.Manifest.Id,
            "VoiceOutputEngine",
            CerebrumStrings.Get(lang, "McmVoiceOutputEngine"),
            voiceOutOptions,
            voiceOutIdx,
            (newIndex, selectedLabel) =>
            {
                string engine = voiceOutOptions[Math.Clamp(newIndex, 0, voiceOutOptions.Length - 1)];
                UpdateConfigAndSave(cfg =>
                {
                    cfg.VoiceOutputEngine = engine;
                    cfg.EnableTts = string.Equals(engine, "HttpTts", StringComparison.OrdinalIgnoreCase);
                    cfg.EnableGeminiLive =
                        string.Equals(engine, "GeminiLive", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cfg.VoiceInputEngine, "GeminiLive", StringComparison.OrdinalIgnoreCase);
                });
                if (!string.Equals(engine, "HttpTts", StringComparison.OrdinalIgnoreCase))
                {
                    _audioPlayback?.Stop();
                }

                Log.Info($"[Cerebrum] MCM VoiceOutputEngine = '{engine}'");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "VoiceOutputEngine", catVoice, string.Empty);

        string[] voiceInOptions = { "Off", "GeminiLive", "WhisperStt" };
        int voiceInIdx = Math.Max(0, Array.FindIndex(voiceInOptions,
            o => string.Equals(o, initialConfig.VoiceInputEngine, StringComparison.OrdinalIgnoreCase)));
        settings.RegisterDropdown(
            Context.Manifest.Id,
            "VoiceInputEngine",
            CerebrumStrings.Get(lang, "McmVoiceInputEngine"),
            voiceInOptions,
            voiceInIdx,
            (newIndex, selectedLabel) =>
            {
                string engine = voiceInOptions[Math.Clamp(newIndex, 0, voiceInOptions.Length - 1)];
                UpdateConfigAndSave(cfg =>
                {
                    cfg.VoiceInputEngine = engine;
                    cfg.EnableStt = string.Equals(engine, "WhisperStt", StringComparison.OrdinalIgnoreCase);
                    cfg.EnableGeminiLive =
                        string.Equals(engine, "GeminiLive", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cfg.VoiceOutputEngine, "GeminiLive", StringComparison.OrdinalIgnoreCase);
                });
                if (_inputController != null)
                {
                    _inputController.IsPushToTalkEnabled = GetConfigSnapshot().IsAnyVoiceInputEnabled;
                }

                Log.Info($"[Cerebrum] MCM VoiceInputEngine = '{engine}'");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "VoiceInputEngine", catVoice, string.Empty);

        settings.RegisterString(
            Context.Manifest.Id,
            "GeminiLiveApiKey",
            CerebrumStrings.Get(lang, "McmGeminiLiveApiKey"),
            initialConfig.GeminiLiveApiKey,
            newValue =>
            {
                string trimmed = (newValue ?? string.Empty).Trim();
                UpdateConfigAndSave(cfg => cfg.GeminiLiveApiKey = trimmed);
                Log.Info($"[Cerebrum][GeminiLive] MCM GeminiLiveApiKey updated: isSet={!string.IsNullOrEmpty(trimmed)}, length={trimmed.Length}.");
            },
            isPassword: true);
        settings.SetSettingMetadata(Context.Manifest.Id, "GeminiLiveApiKey", catVoice, string.Empty);

        string[] geminiLiveModels =
        {
            "gemini-4-live",
            "gemini-live-1",
            "gemini-2.5-flash-native-audio-preview-12-2025"
        };
        int liveModelIdx = Math.Max(0, Array.FindIndex(geminiLiveModels,
            m => string.Equals(m, initialConfig.GeminiLiveModel, StringComparison.OrdinalIgnoreCase)));
        settings.RegisterDropdown(
            Context.Manifest.Id,
            "GeminiLiveModel",
            CerebrumStrings.Get(lang, "McmGeminiLiveModel"),
            geminiLiveModels,
            liveModelIdx,
            (newIndex, selectedLabel) =>
            {
                string model = geminiLiveModels[Math.Clamp(newIndex, 0, geminiLiveModels.Length - 1)];
                UpdateConfigAndSave(cfg => cfg.GeminiLiveModel = model);
                Log.Info($"[Cerebrum][GeminiLive] MCM GeminiLiveModel = '{model}'.");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "GeminiLiveModel", catVoice, string.Empty);

        settings.RegisterString(
            Context.Manifest.Id,
            "TtsEndpointUrl",
            CerebrumStrings.Get(lang, "McmTtsEndpointUrl"),
            initialConfig.TtsEndpointUrl,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.TtsEndpointUrl = (newValue ?? string.Empty).Trim());
                CerebrumConfig snap = GetConfigSnapshot();
                Log.Info($"[Cerebrum] MCM TtsEndpointUrl = '{snap.TtsEndpointUrl}'");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "TtsEndpointUrl", catVoice, string.Empty);

        settings.RegisterString(
            Context.Manifest.Id,
            "SttEndpointUrl",
            CerebrumStrings.Get(lang, "McmSttEndpointUrl"),
            initialConfig.SttEndpointUrl,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.SttEndpointUrl = (newValue ?? string.Empty).Trim());
                CerebrumConfig snap = GetConfigSnapshot();
                Log.Info($"[Cerebrum] MCM SttEndpointUrl = '{snap.SttEndpointUrl}'");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "SttEndpointUrl", catVoice, string.Empty);

        IReadOnlyList<string> micDevices = MicrophoneRecorder.EnumerateInputDevices(
            CerebrumStrings.Get(lang, "McmMicDefaultWindows"),
            Context.Services.GetService(typeof(IAudioService)) as IAudioService);
        int defaultMicDropdownIdx = Math.Clamp(initialConfig.SttMicrophoneDeviceIndex + 1, 0, Math.Max(0, micDevices.Count - 1));
        settings.RegisterDropdown(
            Context.Manifest.Id,
            "SttMicrophone",
            CerebrumStrings.Get(lang, "McmSttMicrophone"),
            micDevices,
            defaultMicDropdownIdx,
            (newIndex, selectedLabel) =>
            {
                int devIdx = newIndex <= 0 ? -1 : newIndex - 1;
                UpdateConfigAndSave(cfg => cfg.SttMicrophoneDeviceIndex = devIdx);
                Log.Info($"[Cerebrum] MCM SttMicrophone = '{selectedLabel}' (deviceIndex={devIdx}).");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "SttMicrophone", catVoice, string.Empty);

        // ---- Co-op settings (Longhouse coop transport) ----

        settings.RegisterBool(
            Context.Manifest.Id,
            "CoopEnabled",
            CerebrumStrings.Get(lang, "McmCoopEnabled"),
            initialConfig.CoopEnabled,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.CoopEnabled = newValue);
                Log.Info($"[Cerebrum][Coop] MCM CoopEnabled = {newValue}");
                _coopSync?.StartForCampaign();
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "CoopEnabled", catCoop, string.Empty);

        string[] coopRoleOptions = { "Auto", "Host", "Guest" };
        int coopRoleIndex = Math.Max(0, Array.FindIndex(coopRoleOptions,
            o => string.Equals(o, initialConfig.CoopRole, StringComparison.OrdinalIgnoreCase)));
        settings.RegisterDropdown(
            Context.Manifest.Id,
            "CoopRole",
            CerebrumStrings.Get(lang, "McmCoopRole"),
            coopRoleOptions,
            coopRoleIndex,
            (newIndex, selectedLabel) =>
            {
                string role = coopRoleOptions[Math.Clamp(newIndex, 0, coopRoleOptions.Length - 1)];
                UpdateConfigAndSave(cfg => cfg.CoopRole = role);
                Log.Info($"[Cerebrum][Coop] MCM CoopRole = '{role}'");
                _coopSync?.StartForCampaign();
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "CoopRole", catCoop, string.Empty);

        settings.RegisterString(
            Context.Manifest.Id,
            "CoopHostAddress",
            CerebrumStrings.Get(lang, "McmCoopHostAddress"),
            initialConfig.CoopHostAddress,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.CoopHostAddress = (newValue ?? string.Empty).Trim());
                CerebrumConfig snap = GetConfigSnapshot();
                Log.Info($"[Cerebrum][Coop] MCM CoopHostAddress = '{snap.CoopHostAddress}'");
                _coopSync?.StartForCampaign();
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "CoopHostAddress", catCoop, string.Empty);

        settings.RegisterString(
            Context.Manifest.Id,
            "CoopHostPort",
            CerebrumStrings.Get(lang, "McmCoopHostPort"),
            initialConfig.CoopHostPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            newValue =>
            {
                if (int.TryParse((newValue ?? string.Empty).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int port))
                {
                    UpdateConfigAndSave(cfg => cfg.CoopHostPort = port);
                    Log.Info($"[Cerebrum][Coop] MCM CoopHostPort = {GetConfigSnapshot().CoopHostPort}");
                    _coopSync?.StartForCampaign();
                }
                else
                {
                    Log.Warn($"[Cerebrum][Coop] MCM CoopHostPort ignored invalid value '{newValue}'.");
                }
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "CoopHostPort", catCoop, string.Empty);

        string[] coopLlmOptions = { "Host", "Own" };
        int coopLlmIndex = Math.Max(0, Array.FindIndex(coopLlmOptions,
            o => string.Equals(o, initialConfig.CoopLlmSource, StringComparison.OrdinalIgnoreCase)));
        settings.RegisterDropdown(
            Context.Manifest.Id,
            "CoopLlmSource",
            CerebrumStrings.Get(lang, "McmCoopLlmSource"),
            coopLlmOptions,
            coopLlmIndex,
            (newIndex, selectedLabel) =>
            {
                string source = coopLlmOptions[Math.Clamp(newIndex, 0, coopLlmOptions.Length - 1)];
                UpdateConfigAndSave(cfg => cfg.CoopLlmSource = source);
                Log.Info($"[Cerebrum][Coop] MCM CoopLlmSource = '{source}' (applies to guest dialogues).");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "CoopLlmSource", catCoop, string.Empty);

        settings.RegisterString(
            Context.Manifest.Id,
            "CoopPlayerName",
            CerebrumStrings.Get(lang, "McmCoopPlayerName"),
            initialConfig.CoopPlayerNameOverride,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.CoopPlayerNameOverride = (newValue ?? string.Empty).Trim());
                Log.Info($"[Cerebrum][Coop] MCM CoopPlayerName override = '{GetConfigSnapshot().CoopPlayerNameOverride}'");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "CoopPlayerName", catCoop, string.Empty);

        // ---- Autonomous group NPC dialogues ----

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableAutonomousNpcDialogues",
            CerebrumStrings.Get(lang, "McmEnableAutonomousNpcDialogues"),
            initialConfig.EnableAutonomousNpcDialogues,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableAutonomousNpcDialogues = newValue);
                if (!newValue)
                {
                    _groupDialogueManager?.Reset();
                }
                else
                {
                    _groupDialogueManager?.TriggerSoon(8f);
                }

                Log.Info($"[Cerebrum][GroupDialogue] MCM EnableAutonomousNpcDialogues = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "EnableAutonomousNpcDialogues", catGroup, string.Empty);

        string[] groupProviderOptions = { "Default", "GeminiLive" };
        int groupProviderIdx = Math.Max(0, Array.FindIndex(groupProviderOptions,
            o => string.Equals(o, initialConfig.GroupDialogueProvider, StringComparison.OrdinalIgnoreCase)));
        settings.RegisterDropdown(
            Context.Manifest.Id,
            "GroupDialogueProvider",
            CerebrumStrings.Get(lang, "McmGroupDialogueProvider"),
            groupProviderOptions,
            groupProviderIdx,
            (newIndex, selectedLabel) =>
            {
                string prov = groupProviderOptions[Math.Clamp(newIndex, 0, groupProviderOptions.Length - 1)];
                UpdateConfigAndSave(cfg => cfg.GroupDialogueProvider = prov);
                _groupDialogueManager?.TriggerSoon(8f);
                Log.Info($"[Cerebrum][GroupDialogue] MCM GroupDialogueProvider = '{prov}'");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "GroupDialogueProvider", catGroup, string.Empty);

        settings.RegisterBool(
            Context.Manifest.Id,
            "GroupDialogueUseVoice",
            CerebrumStrings.Get(lang, "McmGroupDialogueUseVoice"),
            initialConfig.GroupDialogueUseVoice,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.GroupDialogueUseVoice = newValue);
                Log.Info($"[Cerebrum][GroupDialogue] MCM GroupDialogueUseVoice = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "GroupDialogueUseVoice", catGroup, string.Empty);

        settings.RegisterFloat(
            Context.Manifest.Id,
            "AutonomousDialogueIntervalSeconds",
            CerebrumStrings.Get(lang, "McmAutonomousDialogueInterval"),
            initialConfig.AutonomousDialogueIntervalSeconds,
            min: 15f,
            max: 300f,
            step: 15f,
            newValue =>
            {
                int clamped = Math.Clamp((int)MathF.Round(newValue), 15, 600);
                UpdateConfigAndSave(cfg => cfg.AutonomousDialogueIntervalSeconds = clamped);
                Log.Info($"[Cerebrum][GroupDialogue] MCM AutonomousDialogueIntervalSeconds = {clamped}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "AutonomousDialogueIntervalSeconds", catGroup, string.Empty);

        settings.RegisterFloat(
            Context.Manifest.Id,
            "AutonomousDialogueMaxParticipants",
            CerebrumStrings.Get(lang, "McmAutonomousDialogueMaxParticipants"),
            initialConfig.AutonomousDialogueMaxParticipants,
            min: 2f,
            max: 5f,
            step: 1f,
            newValue =>
            {
                int clamped = Math.Clamp((int)MathF.Round(newValue), 2, 5);
                UpdateConfigAndSave(cfg => cfg.AutonomousDialogueMaxParticipants = clamped);
                Log.Info($"[Cerebrum][GroupDialogue] MCM AutonomousDialogueMaxParticipants = {clamped}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "AutonomousDialogueMaxParticipants", catGroup, string.Empty);

        settings.RegisterString(
            Context.Manifest.Id,
            "GroupDialogueJoinKeyVk",
            "Group Join Key (VK)",
            $"0x{initialConfig.GroupDialogueJoinKeyVk:X}",
            newValue =>
            {
                string trimmed = (newValue ?? string.Empty).Trim();
                int parsedVk = 0;
                bool ok = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? int.TryParse(trimmed[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out parsedVk)
                    : int.TryParse(trimmed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out parsedVk);
                if (ok && parsedVk > 0)
                {
                    UpdateConfigAndSave(cfg => cfg.GroupDialogueJoinKeyVk = parsedVk);
                    Log.Info($"[Cerebrum][GroupDialogue] MCM GroupDialogueJoinKeyVk = 0x{parsedVk:X}");
                }
                else
                {
                    Log.Warn($"[Cerebrum][GroupDialogue] MCM GroupDialogueJoinKeyVk ignored invalid value '{newValue}'.");
                }
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "GroupDialogueJoinKeyVk", catGroup, string.Empty);

        // ---- Service buttons (native UMG MCM) ----

        bool isRu = CerebrumStrings.IsRussian(lang);
        settings.RegisterButton(
            Context.Manifest.Id,
            "TestLlmConnection",
            isRu ? "Проверить соединение с LLM" : "Test LLM Connection",
            OnTestLlmConnectionClicked,
            catService);

        settings.RegisterButton(
            Context.Manifest.Id,
            "OpenCurrentSaveFolder",
            isRu ? "Открыть папку текущего сейва" : "Open Current Save Folder",
            OnOpenCurrentSaveFolderClicked,
            catService);

        settings.RegisterButton(
            Context.Manifest.Id,
            "DumpNpcEmotes",
            isRu ? "Дамп эмоций NPC" : "Dump NPC Emotes",
            () => DumpEmoteCapabilitiesOnce(force: true),
            catService);

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableDevMode",
            CerebrumStrings.Get(lang, "McmEnableDevMode"),
            initialConfig.EnableDevMode,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableDevMode = newValue);
                Log.Info($"[Cerebrum] MCM EnableDevMode = {newValue}");
            });
        settings.SetSettingMetadata(Context.Manifest.Id, "EnableDevMode", catService, string.Empty);

        settings.RegisterButton(
            Context.Manifest.Id,
            "ShowOnboarding",
            CerebrumStrings.Get(lang, "McmShowOnboarding"),
            () => ShowOnboardingWizard(saveDirForMarker: null, force: true),
            catService);

        // ---- About & Links ----

        string catAbout = CerebrumStrings.Get(lang, "McmCatAbout");
        settings.RegisterButton(
            Context.Manifest.Id,
            "AboutAuthor",
            CerebrumStrings.Get(lang, "McmAuthorLabel"),
            () => OpenExternalUrl("https://github.com/demxzeth"),
            catAbout);

        settings.RegisterButton(
            Context.Manifest.Id,
            "AboutGithub",
            CerebrumStrings.Get(lang, "McmOpenGithub"),
            () => OpenExternalUrl("https://github.com/demxzeth/Project-Cerebrum"),
            catAbout);

        settings.RegisterButton(
            Context.Manifest.Id,
            "AboutNexus",
            CerebrumStrings.Get(lang, "McmOpenNexus"),
            () => OpenExternalUrl("https://www.nexusmods.com/medievaldynasty/mods/175"),
            catAbout);
    }

    private void OpenExternalUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"[Cerebrum] Failed to open URL '{url}': {ex.Message}");
        }
    }

    private void DumpEmoteCapabilitiesOnce(bool force)
    {
        if (_gameplayHub?.NpcAnimation is null)
        {
            if (force)
            {
                _overlayNotifications?.ShowToast("NpcAnimationService unavailable.", OverlayToastSeverity.Warning, 6f);
            }

            return;
        }

        if (!force && Interlocked.CompareExchange(ref _emoteCapabilitiesDumped, 1, 0) != 0)
        {
            return;
        }

        try
        {
            IReadOnlyList<string> emoteCaps = _gameplayHub.NpcAnimation.DumpEmoteCapabilities();
            Log.Info($"[Cerebrum][Emote] Capabilities ({emoteCaps.Count}): {string.Join(" | ", emoteCaps)}");
            if (force)
            {
                bool ru = CerebrumStrings.IsRussian(GetConfigSnapshot().Language);
                string msg = ru
                    ? $"Дамп эмоций NPC записан в лог ({emoteCaps.Count} записей)."
                    : $"NPC emote capabilities dumped to log ({emoteCaps.Count} entries).";
                _overlayNotifications?.ShowToast(msg, OverlayToastSeverity.Info, 6f);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[Cerebrum][Emote] DumpEmoteCapabilities failed: {ex.Message}");
            if (force)
            {
                _overlayNotifications?.ShowToast(ex.Message, OverlayToastSeverity.Error, 6f);
            }
        }
    }

    private void OnTestLlmConnectionClicked()
    {
        CerebrumConfig cfg = GetConfigSnapshot();
        bool ru = CerebrumStrings.IsRussian(cfg.Language);
        string providerLabel = cfg.IsAntigravityProvider() ? "Antigravity" : cfg.Provider.ToString();

        if (_llmClient is null)
        {
            _overlayNotifications?.ShowToast(
                ru ? "LLM клиент ещё не инициализирован." : "LLM client is not initialized yet.",
                OverlayToastSeverity.Warning,
                6f);
            return;
        }

        const string toastKey = "cerebrum_llm_test";
        _overlayNotifications?.ShowOrUpdateToast(
            toastKey,
            ru ? $"Проверка соединения с {providerLabel}..." : $"Testing connection to {providerLabel}...",
            OverlayToastSeverity.Info,
            45f);

        _ = Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var ping = new[] { new ChatMessage(ChatRole.User, "Reply with OK.") };
                LlmCompletionResult res = await _llmClient.CompleteChatAsync(ping, includeTools: false, cts.Token).ConfigureAwait(false);
                sw.Stop();
                string replyPreview = string.IsNullOrWhiteSpace(res.Content) ? "<empty>" : res.Content.Trim();
                if (replyPreview.Length > 40) replyPreview = replyPreview[..37] + "...";
                string okMsg = ru
                    ? $"{providerLabel}: OK ({sw.ElapsedMilliseconds} мс) — {replyPreview}"
                    : $"{providerLabel}: OK ({sw.ElapsedMilliseconds} ms) — {replyPreview}";
                Log.Info($"[Cerebrum][Diagnostics] {okMsg}");
                _overlayNotifications?.ShowOrUpdateToast(toastKey, okMsg, OverlayToastSeverity.Info, 10f);
            }
            catch (Exception ex)
            {
                sw.Stop();
                ClassifiedLlmError classified = LlmErrorClassifier.Classify(ex, cfg.Language, providerLabel);
                Log.Warn($"[Cerebrum][Diagnostics] LLM test failed ({sw.ElapsedMilliseconds} ms): {classified.UserMessage}");
                _overlayNotifications?.ShowOrUpdateToast(
                    toastKey,
                    classified.UserMessage,
                    classified.Severity >= 2 ? OverlayToastSeverity.Error : OverlayToastSeverity.Warning,
                    10f);
            }
        });
    }

    private void ShowOnboardingWizard(string? saveDirForMarker, bool force)
    {
        if (_overlayNotifications is null)
        {
            return;
        }

        if (!force && Interlocked.CompareExchange(ref _onboardingShownThisSession, 1, 0) != 0)
        {
            return;
        }

        string lang = GetConfigSnapshot().Language;
        string cerebrumLogPath = _fileLogger?.LogFilePath ?? Path.Combine(Context.ModDirectory, "cerebrum.log");
        string longhouseLogPath = Path.Combine(
            Path.GetFullPath(Path.Combine(Context.ModDirectory, "..", "..")),
            "Longhouse", "Logs", "longhouse_native.log");

        var pages = new List<string>(7)
        {
            CerebrumStrings.Get(lang, "OnboardingPage0", cerebrumLogPath, longhouseLogPath),
            CerebrumStrings.Get(lang, "OnboardingPage1", cerebrumLogPath, longhouseLogPath),
            CerebrumStrings.Get(lang, "OnboardingPage2", cerebrumLogPath, longhouseLogPath),
            CerebrumStrings.Get(lang, "OnboardingPage3", cerebrumLogPath, longhouseLogPath),
            CerebrumStrings.Get(lang, "OnboardingPage4", cerebrumLogPath, longhouseLogPath),
            CerebrumStrings.Get(lang, "OnboardingPage5", cerebrumLogPath, longhouseLogPath),
            CerebrumStrings.Get(lang, "OnboardingPage6", cerebrumLogPath, longhouseLogPath)
        };

        string title = CerebrumStrings.Get(lang, "OnboardingTitle");
        string primaryBtn = CerebrumStrings.Get(lang, "OnboardingPrimaryBtn");
        string closeBtn = CerebrumStrings.Get(lang, "OnboardingCloseBtn");

        _overlayNotifications.ShowModalWizard("cerebrum_onboarding", title, pages, primaryBtn, closeBtn, _ =>
        {
            if (!string.IsNullOrWhiteSpace(saveDirForMarker))
            {
                try
                {
                    Directory.CreateDirectory(saveDirForMarker);
                    File.WriteAllText(Path.Combine(saveDirForMarker, "onboarding_seen.flag"), DateTimeOffset.UtcNow.ToString("O"));
                }
                catch
                {
                    // Non-fatal marker write error.
                }
            }
        });
    }

    private void OnOpenCurrentSaveFolderClicked()
    {
        try
        {
            string slotId = GetWorldContext().SaveSlotId;
            string saveDir = MemoryPathResolver.ResolveSaveDirectory(Context.ModDirectory, slotId);
            Directory.CreateDirectory(saveDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", saveDir)
            {
                UseShellExecute = true
            });
            Log.Info($"[Cerebrum][Diagnostics] Opened save folder: '{saveDir}'.");
        }
        catch (Exception ex)
        {
            Log.Warn($"[Cerebrum][Diagnostics] Failed to open save folder: {ex.Message}");
            _overlayNotifications?.ShowToast(ex.Message, OverlayToastSeverity.Error, 6f);
        }
    }

    private void UpdateConfigAndSave(Action<CerebrumConfig> mutate)
    {
        lock (_configSync)
        {
            mutate(_config);
            _config.ValidateAndNormalize();

            if (!string.IsNullOrWhiteSpace(_configFilePath))
            {
                _config.Save(_configFilePath);
            }
            else
            {
                Config.Save(_config);
            }
        }
    }

    private static LlmProviderPreset ResolveInitialProviderPreset(CerebrumConfig config)
    {
        if (config.IsAntigravityProvider())
        {
            return LlmProviderPreset.Antigravity;
        }

        if (Enum.IsDefined(config.Provider) && config.Provider != LlmProviderPreset.Ollama)
        {
            return config.Provider;
        }

        return DetectProviderPreset(config.ApiBaseUrl);
    }

    private static LlmProviderPreset DetectProviderPreset(string? apiBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(apiBaseUrl))
        {
            return LlmProviderPreset.Ollama;
        }

        string url = apiBaseUrl.Trim();
        if (url.StartsWith(CerebrumConfig.AntigravityApiBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            return LlmProviderPreset.Antigravity;
        }

        foreach (LlmProviderPresetInfo info in CerebrumConfig.ProviderPresets)
        {
            if (url.Contains(info.ApiBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                return info.Preset;
            }
        }

        if (url.Contains("1234", StringComparison.OrdinalIgnoreCase)) return LlmProviderPreset.LmStudio;
        if (url.Contains("openai.com", StringComparison.OrdinalIgnoreCase)) return LlmProviderPreset.OpenAi;
        if (url.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase)) return LlmProviderPreset.DeepSeek;
        if (url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase)) return LlmProviderPreset.OpenRouter;
        if (url.Contains("groq.com", StringComparison.OrdinalIgnoreCase)) return LlmProviderPreset.Groq;
        if (url.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase)) return LlmProviderPreset.Gemini;

        return LlmProviderPreset.Ollama;
    }

    private void SubscribeLifecycleEvents()
    {
        if (Context.Services.GetService(typeof(IEventBus)) is not IEventBus eventBus)
        {
            return;
        }

        _seasonChangedSub = eventBus.Subscribe<SeasonChangedEvent>(evt =>
        {
            lock (_worldSync)
            {
                _worldContext = _worldContext with
                {
                    Season = evt.NewSeason.ToString(),
                    Year = evt.Year
                };
            }

            CerebrumConfig cfg = GetConfigSnapshot();
            if (cfg.EnableDynamicQuestsAndLoans && _campaignLedger is not null && _gameplayHub?.Npc is not null)
            {
                try
                {
                    var residents = _gameplayHub.Npc.FindNearbyNpcs(radiusMeters: 300f)
                        .Where(n => n.IsPlayerVillager)
                        .Select(n => (NpcDossierStore.BuildReadableNpcId(n.PersistentNpcId, n.DisplayName), n.DisplayName))
                        .ToArray();
                    new VillageIncidentDirector(_campaignLedger)
                        .TryGenerateSeasonalIncident(evt.Year, evt.NewSeason.ToString(), residents, cfg.Language);
                }
                catch (Exception ex)
                {
                    Log.Warn($"[Cerebrum][Incident] Failed on SeasonChangedEvent: {ex.Message}");
                }
            }

            Log.Debug($"[Cerebrum] WorldContext updated: Season={evt.NewSeason}, Year={evt.Year}");
        });

        _dayChangedSub = eventBus.Subscribe<DayChangedEvent>(evt =>
        {
            WorldContext updated;
            lock (_worldSync)
            {
                _worldContext = _worldContext with
                {
                    Day = evt.NewDay,
                    Season = evt.CurrentSeason.ToString(),
                    Year = evt.Year
                };
                updated = _worldContext;
            }

            CerebrumConfig cfg = GetConfigSnapshot();
            if (cfg.EnableDynamicQuestsAndLoans && _campaignLedger is not null)
            {
                try
                {
                    new LoanService(_campaignLedger).ProcessOverdueLoans(
                        GameDayCalculator.ComputeInGameDay(updated),
                        _memoryStore,
                        language: cfg.Language);
                }
                catch (Exception ex)
                {
                    Log.Warn($"[Cerebrum][Loan] Failed processing overdue loans: {ex.Message}");
                }
            }

            _ambientChatterBridge?.OnDayChanged(updated);
            Log.Debug($"[Cerebrum] WorldContext updated: Day={evt.NewDay}, Season={evt.CurrentSeason}, Year={evt.Year}");
        });

        _saveLoadedSub = eventBus.Subscribe<SaveLoadedEvent>(evt =>
        {
            if (_pendingNewCampaign || (DateTime.UtcNow - _lastNewCampaignStartedUtc) < TimeSpan.FromSeconds(10))
            {
                Log.Info($"[Cerebrum][Campaign] Skipping early SaveLoadedEvent ('{evt.SaveSlotName}') because new campaign start is active.");
                return;
            }

            string? worldFingerprint = BuildCurrentWorldFingerprint();
            string campaignId = _campaignTracker?.ResolveForLoadedSlot(evt.SaveSlotName, evt.SaveFilePath, worldFingerprint)
                ?? MemoryPathResolver.SanitizeSaveSlotId(evt.SaveSlotName);
            _campaignTracker?.SetActiveCampaign(campaignId);
            _gameplayHub?.Village?.InvalidateCache();
            long newGen = SwitchSessionToCampaign(campaignId);
            RefreshWorldContextFromLive();
            DumpEmoteCapabilitiesOnce(force: false);
            _groupDialogueManager?.TriggerSoon(20f);
            Log.Info($"[Cerebrum] Save loaded: '{evt.SaveSlotName}' (file='{evt.SaveFilePath}', quickOrAuto={evt.IsQuickOrAutoSave}, fp='{worldFingerprint}') -> campaign '{campaignId}' (generation={newGen}).");

            if (CampaignSessionTracker.IsPlaceholderFingerprint(worldFingerprint))
            {
                ScheduleDeferredFingerprintRecheck(evt.SaveSlotName, evt.SaveFilePath, newGen);
            }
        });

        _saveSavingSub = eventBus.Subscribe<SaveSavingEvent>(evt =>
        {
            if (_campaignTracker != null && !string.IsNullOrWhiteSpace(_lastHealthySaveSlotId))
            {
                if (!string.IsNullOrWhiteSpace(evt.SaveSlotName))
                {
                    _campaignTracker.BindSlotToCampaign(evt.SaveSlotName, _lastHealthySaveSlotId);
                }

                string? fileStem = !string.IsNullOrWhiteSpace(evt.SaveFilePath)
                    ? Path.GetFileNameWithoutExtension(evt.SaveFilePath)
                    : null;
                if (!string.IsNullOrWhiteSpace(fileStem))
                {
                    _campaignTracker.BindSlotToCampaign(fileStem, _lastHealthySaveSlotId);
                }

                Log.Info($"[Cerebrum][Campaign] Bound save slot='{evt.SaveSlotName}', file='{evt.SaveFilePath}' -> campaign '{_lastHealthySaveSlotId}'.");
            }
        });

        _newCampaignSub = eventBus.Subscribe<NewCampaignStartedEvent>(evt =>
        {
            _pendingNewCampaign = false;
            _lastNewCampaignStartedUtc = DateTime.UtcNow;
            string campaignId = _campaignTracker?.CreateNewCampaign()
                ?? $"save_{Guid.NewGuid().ToString("N")[..8]}";
            long newGen = SwitchSessionToCampaign(campaignId);
            RefreshWorldContextFromLive();
            Log.Info($"[Cerebrum][Campaign] NewCampaignStartedEvent ('{evt.WorldKey}'): isolated folder '{campaignId}' (generation={newGen}).");
        });

        _playerSpawnedSub = eventBus.Subscribe<PlayerSpawnedEvent>(spawnEvt =>
        {
            if (_pendingNewCampaign)
            {
                _pendingNewCampaign = false;
                _lastNewCampaignStartedUtc = DateTime.UtcNow;
                string campaignId = _campaignTracker?.CreateNewCampaign()
                    ?? $"save_{Guid.NewGuid().ToString("N")[..8]}";
                long newGen = SwitchSessionToCampaign(campaignId);
                RefreshWorldContextFromLive();
                Log.Info($"[Cerebrum][Campaign] Started new campaign in isolated folder '{campaignId}' (generation={newGen}).");
                return;
            }

            if (Context.Services.GetService(typeof(ISaveSessionService)) is ISaveSessionService saveSession &&
                (!string.IsNullOrWhiteSpace(saveSession.ActiveSaveSlotName) || !string.IsNullOrWhiteSpace(saveSession.LastTouchedSaveFilePath)))
            {
                string? worldFingerprint = BuildCurrentWorldFingerprint();
                string resolved = _campaignTracker?.ResolveForLoadedSlot(saveSession.ActiveSaveSlotName, saveSession.LastTouchedSaveFilePath, worldFingerprint)
                    ?? MemoryPathResolver.SanitizeSaveSlotId(saveSession.ActiveSaveSlotName);
                if (!string.Equals(_lastHealthySaveSlotId, resolved, StringComparison.OrdinalIgnoreCase))
                {
                    long newGen = SwitchSessionToCampaign(resolved);
                    RefreshWorldContextFromLive();
                    Log.Info($"[Cerebrum][Campaign] PlayerSpawned resolved active save '{saveSession.ActiveSaveSlotName}' (fp='{worldFingerprint}') -> campaign '{resolved}' (generation={newGen}).");
                }
                else
                {
                    RefreshWorldContextFromLive();
                }
            }

            if (!string.IsNullOrWhiteSpace(_pendingOnboardingCampaignDir))
            {
                string targetDir = _pendingOnboardingCampaignDir;
                _pendingOnboardingCampaignDir = null;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1500).ConfigureAwait(false);
                    ShowOnboardingWizard(targetDir, force: false);
                });
            }
        });
    }

    private long SwitchSessionToCampaign(string campaignId)
    {
        long newGen = Interlocked.Increment(ref _saveGeneration);

        CancellationTokenSource oldCts;
        lock (_sessionSync)
        {
            oldCts = _sessionCts;
            _sessionCts = new CancellationTokenSource();
            try
            {
                oldCts.Cancel();
            }
            catch
            {
                // Ignore cancellation errors.
            }
        }

        bool drained = _dialogueBridge?.ResetForSaveChange() ?? true;
        _gameplayHub?.Village?.InvalidateCache();
        _groupDialogueManager?.Reset();
        _spatialVoice?.Stop();
        _companionController?.StopAllActors();
        _actionExecutor?.ClearSessionModifiers();
        _chatterGenerator?.Reset();

        if (drained)
        {
            try
            {
                oldCts.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }
        }

        lock (_worldSync)
        {
            _worldContext = _worldContext with { SaveSlotId = campaignId };
        }

        SwitchMemoryDatabase(campaignId);
        RefreshWorldContextFromLive();
        _coopSync?.StartForCampaign();
        return newGen;
    }

    private void RefreshWorldContextFromLive()
    {
        try
        {
            WorldContext baseCtx;
            lock (_worldSync)
            {
                baseCtx = _worldContext;
            }

            if (Context.Services.GetService(typeof(IGameLifecycleService)) is IGameLifecycleService lifecycle)
            {
                baseCtx = baseCtx with
                {
                    Season = lifecycle.CurrentSeason.ToString(),
                    Year = lifecycle.CurrentYear,
                    Day = lifecycle.CurrentDay
                };
            }

            WorldContext live = _gameplayHub?.BuildLiveWorldContext(baseCtx) ?? baseCtx;
            lock (_worldSync)
            {
                _worldContext = live;
            }
        }
        catch
        {
            // Keep previous world context if live query fails.
        }
    }

    private void ScheduleDeferredFingerprintRecheck(string? slotName, string? filePath, long expectedGen)
    {
        var dispatcher = Context.Services.GetService(typeof(IGameThreadDispatcher)) as IGameThreadDispatcher;
        if (dispatcher is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500).ConfigureAwait(false);
                if (GetSaveGeneration() != expectedGen)
                {
                    return;
                }

                dispatcher.Enqueue(() =>
                {
                    if (GetSaveGeneration() != expectedGen)
                    {
                        return;
                    }

                    _gameplayHub?.Village?.InvalidateCache();
                    string? freshFp = BuildCurrentWorldFingerprint();
                    if (CampaignSessionTracker.IsPlaceholderFingerprint(freshFp))
                    {
                        return;
                    }

                    string resolved = _campaignTracker?.ResolveForLoadedSlot(slotName, filePath, freshFp)
                        ?? MemoryPathResolver.SanitizeSaveSlotId(slotName);
                    if (!string.Equals(_lastHealthySaveSlotId, resolved, StringComparison.OrdinalIgnoreCase))
                    {
                        long nextGen = SwitchSessionToCampaign(resolved);
                        Log.Info($"[Cerebrum][Campaign] Deferred fingerprint recheck switched '{slotName}' (fp='{freshFp}') -> campaign '{resolved}' (generation={nextGen}).");
                    }
                    else
                    {
                        RefreshWorldContextFromLive();
                    }

                    _groupDialogueManager?.TriggerSoon(20f);
                });
            }
            catch
            {
                // Non-fatal deferred recheck error.
            }
        });
    }

    private void SwitchMemoryDatabase(string saveSlotId)
    {
        lock (_memorySync)
        {
            if (_memoryStore == null)
            {
                _memoryHealthy = false;
                return;
            }

            string sanitizedSlot = MemoryPathResolver.SanitizeSaveSlotId(saveSlotId);
            try
            {
                string saveDir = MemoryPathResolver.ResolveSaveDirectory(Context.ModDirectory, sanitizedSlot);
                string savesRoot = Path.Combine(Context.ModDirectory, MemoryPathResolver.SavesDirectoryName);
                JsonFileStorage.CleanupStaleTempFiles(savesRoot);
                JsonFileStorage.CleanupStaleTempFiles(saveDir);
                _memoryStore.Initialize(saveDir, sanitizedSlot, GetWorldContext().PlayerName);
                _dossierStore?.SetSaveDirectory(saveDir);
                _campaignLedger?.SetSaveDirectory(saveDir);
                LoadPromptTemplatesForSave(sanitizedSlot);
                _lastHealthySaveSlotId = sanitizedSlot;
                _memoryHealthy = true;
                string onboardingFlag = Path.Combine(saveDir, "onboarding_seen.flag");
                if (!File.Exists(onboardingFlag))
                {
                    _pendingOnboardingCampaignDir = saveDir;
                }
                Log.Info($"[Cerebrum] JSON memory store ready at '{saveDir}', dossiers at '{Path.Combine(saveDir, "npcs")}'.");
            }
            catch (Exception ex)
            {
                _memoryHealthy = false;
                Log.Error($"[Cerebrum] Failed to initialize JSON memory store for slot '{saveSlotId}': {ex.Message}");

                if (!string.IsNullOrWhiteSpace(_lastHealthySaveSlotId) &&
                    !string.Equals(_lastHealthySaveSlotId, sanitizedSlot, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        string fallbackDir = MemoryPathResolver.ResolveSaveDirectory(Context.ModDirectory, _lastHealthySaveSlotId);
                        _memoryStore.Initialize(fallbackDir, _lastHealthySaveSlotId, GetWorldContext().PlayerName);
                        _dossierStore?.SetSaveDirectory(fallbackDir);
                        _memoryHealthy = true;
                        Log.Warn($"[Cerebrum] Rolled back JSON memory store to previous healthy slot '{_lastHealthySaveSlotId}'.");
                    }
                    catch (Exception rollbackEx)
                    {
                        _memoryHealthy = false;
                        Log.Error($"[Cerebrum] Rollback to slot '{_lastHealthySaveSlotId}' also failed: {rollbackEx.Message}");
                    }
                }
            }
        }
    }

    private string? BuildCurrentWorldFingerprint()
    {
        try
        {
            string region = _gameplayHub?.WorldEnvironment?.GetCurrentMapRegion() ?? string.Empty;
            VillageOverviewSnapshot? ov = _gameplayHub?.Village?.GetPlayerVillageOverview();
            if (ov is null)
            {
                return string.IsNullOrWhiteSpace(region) ? null : region;
            }

            return $"{region}|pop:{ov.PopulationCount}|rep:{(int)MathF.Round(ov.DynastyReputation)}|bld:{ov.BuildingCount}";
        }
        catch
        {
            return null;
        }
    }

    private void RegisterManagementUiHooks(UFunctionHookRegistry hooks)
    {
        void OnManagementUpdated(UFunctionHookContext ctx)
        {
            if (ctx.UObject != 0)
            {
                try
                {
                    _gameplayHub?.Village?.UpdateFromManagementWidget(ctx.UObject);
                }
                catch
                {
                    // Ignore transient UMG read errors.
                }
            }
        }

        try
        {
            _mgmtFoodHook = hooks.Register(Context.Manifest.Id, "UI_Book_Management_C.UpdateFoodDemand", UFunctionHookPhase.Postfix, OnManagementUpdated);
            _mgmtWaterHook = hooks.Register(Context.Manifest.Id, "UI_Book_Management_C.UpdateWaterDemand", UFunctionHookPhase.Postfix, OnManagementUpdated);
            _mgmtWoodHook = hooks.Register(Context.Manifest.Id, "UI_Book_Management_C.UpdateWoodDemand", UFunctionHookPhase.Postfix, OnManagementUpdated);
            Log.Info("[Cerebrum][Village] Registered UI_Book_Management_C Postfix hooks (Food/Water/Wood demand).");
        }
        catch (Exception ex)
        {
            Log.Warn($"[Cerebrum][Village] Failed to register UI_Book_Management_C hooks: {ex.Message}");
        }
    }

    private void InitializePromptTemplates()
    {
        LoadPromptTemplatesForSave(GetWorldContext().SaveSlotId);
    }

    private void LoadPromptTemplatesForSave(string? saveSlotId)
    {
        lock (_promptsSync)
        {
            string savePromptsPath = MemoryPathResolver.ResolvePromptsPath(Context.ModDirectory, saveSlotId);
            string globalPromptsPath = Path.Combine(Context.ModDirectory, MemoryPathResolver.PromptsFileName);
            _promptsFilePath = savePromptsPath;

            try
            {
                string? saveDir = Path.GetDirectoryName(savePromptsPath);
                if (!string.IsNullOrWhiteSpace(saveDir))
                {
                    Directory.CreateDirectory(saveDir);
                }

                if (!File.Exists(savePromptsPath))
                {
                    if (File.Exists(globalPromptsPath))
                    {
                        File.Copy(globalPromptsPath, savePromptsPath, overwrite: false);
                        Log.Info($"[Cerebrum] Copied global prompts.json into save folder '{savePromptsPath}'.");
                    }
                    else
                    {
                        PromptTemplates defaults = PromptTemplates.CreateDefault();
                        defaults.Save(savePromptsPath);
                        Log.Info($"[Cerebrum] Created default per-save prompts.json at '{savePromptsPath}'.");
                    }
                }

                _promptTemplates = PromptTemplates.LoadOrCreate(savePromptsPath);
                _promptsLastWriteUtc = File.Exists(savePromptsPath)
                    ? File.GetLastWriteTimeUtc(savePromptsPath)
                    : DateTime.MinValue;
                Log.Info($"[Cerebrum] Prompt templates loaded for save '{saveSlotId}' from '{savePromptsPath}'.");
            }
            catch (Exception ex)
            {
                _promptTemplates = PromptTemplates.CreateDefault();
                _promptsLastWriteUtc = DateTime.MinValue;
                Log.Warn($"[Cerebrum] Failed to load prompts.json from '{savePromptsPath}', using defaults: {ex.Message}");
            }
        }
    }

    private PromptTemplates GetPromptTemplates()
    {
        lock (_promptsSync)
        {
            if (string.IsNullOrWhiteSpace(_promptsFilePath))
            {
                return _promptTemplates;
            }

            try
            {
                if (File.Exists(_promptsFilePath))
                {
                    DateTime currentWriteUtc = File.GetLastWriteTimeUtc(_promptsFilePath);
                    if (currentWriteUtc != _promptsLastWriteUtc)
                    {
                        PromptTemplates reloaded = PromptTemplates.LoadOrCreate(_promptsFilePath);
                        _promptTemplates = reloaded;
                        _promptsLastWriteUtc = currentWriteUtc;
                        Log.Info($"[Cerebrum] Hot-reloaded prompts.json (modified {currentWriteUtc:O}).");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[Cerebrum] Hot-reload of prompts.json failed (keeping previous templates): {ex.Message}");
            }

            return _promptTemplates;
        }
    }

    private WorldContext GetWorldContext()
    {
        lock (_worldSync)
        {
            return _worldContext;
        }
    }

    private CerebrumConfig GetConfigSnapshot()
    {
        lock (_configSync)
        {
            return _config.CreateSnapshot();
        }
    }

    private bool IsMemoryHealthy() => _memoryHealthy;

    private long GetSaveGeneration() => Interlocked.Read(ref _saveGeneration);

    private CancellationToken GetSessionToken()
    {
        lock (_sessionSync)
        {
            return _sessionCts.Token;
        }
    }
}
