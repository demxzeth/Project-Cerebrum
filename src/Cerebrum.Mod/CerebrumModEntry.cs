using Cerebrum.Core.Audio;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Gameplay;
using Cerebrum.Core.Llm;
using Cerebrum.Core.Localization;
using Cerebrum.Core.Memory;
using Cerebrum.Core.Prompts;
using Cerebrum.Core.Tools;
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
        "ru",
        "en"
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
        _audioPlayback = new AudioPlaybackService(Log);
        _micRecorder = new MicrophoneRecorder(Log);
        _npcExtractor = new NpcContextExtractor();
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
                GetConfigSnapshot);
            _inputController = new FreeTextInputController(dispatcher, Log)
            {
                Language = _config.Language,
                IsEnabled = _config.EnableAiDialogue,
                ToggleHotkeyVk = _config.FreeTextToggleHotkeyVk,
                IsPushToTalkEnabled = _config.EnableStt,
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
                });

            if (Context.Services.GetService(typeof(UFunctionHookRegistry)) is UFunctionHookRegistry hooks)
            {
                _dialogueBridge.RegisterHooks(hooks);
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
    }

    public override void OnTick(float deltaSeconds)
    {
        _inputController?.EnsureHookInstalledThrottled();
        _companionController?.OnTick(deltaSeconds);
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

        _inputController?.Dispose();
        _inputController = null;

        _companionController?.Dispose();
        _companionController = null;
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

        int defaultLangIndex = CerebrumStrings.IsRussian(lang) ? 0 : 1;
        settings.RegisterDropdown(
            Context.Manifest.Id,
            "Language",
            CerebrumStrings.Get(lang, "McmLanguage"),
            LanguageDropdownOptions,
            defaultLangIndex,
            (newIndex, selectedLang) =>
            {
                string normalized = selectedLang.Trim().ToLowerInvariant();
                UpdateConfigAndSave(cfg => cfg.Language = normalized);
                if (_inputController != null)
                {
                    _inputController.Language = normalized;
                }

                Log.Info($"[Cerebrum] MCM Language = '{normalized}'");
            });

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableTts",
            CerebrumStrings.Get(lang, "McmEnableTts"),
            initialConfig.EnableTts,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableTts = newValue);
                if (!newValue)
                {
                    _audioPlayback?.Stop();
                }

                Log.Info($"[Cerebrum] MCM EnableTts = {newValue}");
            });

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

        settings.RegisterBool(
            Context.Manifest.Id,
            "EnableStt",
            CerebrumStrings.Get(lang, "McmEnableStt"),
            initialConfig.EnableStt,
            newValue =>
            {
                UpdateConfigAndSave(cfg => cfg.EnableStt = newValue);
                if (_inputController != null)
                {
                    _inputController.IsPushToTalkEnabled = newValue;
                }

                Log.Info($"[Cerebrum] MCM EnableStt = {newValue}");
            });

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

        IReadOnlyList<string> micDevices = MicrophoneRecorder.EnumerateInputDevices(
            CerebrumStrings.Get(lang, "McmMicDefaultWindows"));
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
            _pendingNewCampaign = false;
            string campaignId = _campaignTracker?.ResolveForLoadedSlot(evt.SaveSlotName, evt.SaveFilePath)
                ?? MemoryPathResolver.SanitizeSaveSlotId(evt.SaveSlotName);
            _campaignTracker?.SetActiveCampaign(campaignId);
            long newGen = SwitchSessionToCampaign(campaignId);
            Log.Info($"[Cerebrum] Save loaded: '{evt.SaveSlotName}' (file='{evt.SaveFilePath}', quickOrAuto={evt.IsQuickOrAutoSave}) -> campaign '{campaignId}' (generation={newGen}).");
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
            string campaignId = _campaignTracker?.CreateNewCampaign()
                ?? $"campaign_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}";
            long newGen = SwitchSessionToCampaign(campaignId);
            Log.Info($"[Cerebrum][Campaign] NewCampaignStartedEvent ('{evt.WorldKey}'): isolated folder '{campaignId}' (generation={newGen}).");
        });

        _playerSpawnedSub = eventBus.Subscribe<PlayerSpawnedEvent>(_ =>
        {
            if (_pendingNewCampaign)
            {
                _pendingNewCampaign = false;
                string campaignId = _campaignTracker?.CreateNewCampaign()
                    ?? $"campaign_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}";
                long newGen = SwitchSessionToCampaign(campaignId);
                Log.Info($"[Cerebrum][Campaign] Started new campaign in isolated folder '{campaignId}' (generation={newGen}).");
                return;
            }

            if (Context.Services.GetService(typeof(ISaveSessionService)) is ISaveSessionService saveSession &&
                (!string.IsNullOrWhiteSpace(saveSession.ActiveSaveSlotName) || !string.IsNullOrWhiteSpace(saveSession.LastTouchedSaveFilePath)))
            {
                string resolved = _campaignTracker?.ResolveForLoadedSlot(saveSession.ActiveSaveSlotName, saveSession.LastTouchedSaveFilePath)
                    ?? MemoryPathResolver.SanitizeSaveSlotId(saveSession.ActiveSaveSlotName);
                if (!string.Equals(_lastHealthySaveSlotId, resolved, StringComparison.OrdinalIgnoreCase))
                {
                    long newGen = SwitchSessionToCampaign(resolved);
                    Log.Info($"[Cerebrum][Campaign] PlayerSpawned resolved active save '{saveSession.ActiveSaveSlotName}' -> campaign '{resolved}' (generation={newGen}).");
                }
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
        return newGen;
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
                _memoryStore.Initialize(saveDir, sanitizedSlot, GetWorldContext().PlayerName);
                _dossierStore?.SetSaveDirectory(saveDir);
                _campaignLedger?.SetSaveDirectory(saveDir);
                _lastHealthySaveSlotId = sanitizedSlot;
                _memoryHealthy = true;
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

    private void InitializePromptTemplates()
    {
        lock (_promptsSync)
        {
            _promptsFilePath = Path.Combine(Context.ModDirectory, "prompts.json");
            try
            {
                _promptTemplates = PromptTemplates.LoadOrCreate(_promptsFilePath);
                _promptsLastWriteUtc = File.Exists(_promptsFilePath)
                    ? File.GetLastWriteTimeUtc(_promptsFilePath)
                    : DateTime.MinValue;
                Log.Info($"[Cerebrum] Prompt templates loaded from '{_promptsFilePath}'.");
            }
            catch (Exception ex)
            {
                _promptTemplates = PromptTemplates.CreateDefault();
                Log.Warn($"[Cerebrum] Failed to load prompts.json from '{_promptsFilePath}', using defaults: {ex.Message}");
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
