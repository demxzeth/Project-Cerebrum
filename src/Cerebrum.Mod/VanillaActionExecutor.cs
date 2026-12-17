using System.Globalization;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Gameplay;
using Cerebrum.Core.Localization;
using Cerebrum.Core.Memory;
using Cerebrum.Core.Tools;
using Cerebrum.Mod.Gameplay;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Game;
using Longhouse.UE5;

namespace Cerebrum.Mod;

/// <summary>
/// Executes validated <see cref="ToolCallRequest"/> actions strictly on the UE4 Game Thread
/// via <see cref="IGameThreadDispatcher"/>.
/// </summary>
public sealed class VanillaActionExecutor
{
    private static readonly (string Category, string[] Keywords)[] ReplyHintSynonyms =
    [
        ("trade", ["торгов", "товар", "покаж", "куп", "прод", "лавк", "trade", "shop", "buy", "sell", "wares", "goods"]),
        ("quest", ["квест", "задан", "поручен", "помощ", "дело", "quest", "task", "help", "work"]),
        ("recruit", ["вербов", "поселен", "деревн", "присоедин", "recruit", "join", "village", "settlement"]),
        ("romance", ["романт", "флирт", "комплимент", "люб", "свидан", "romance", "flirt", "compliment", "love", "affection"]),
        ("farewell", ["свидан", "проща", "пока", "ухожу", "bye", "goodbye", "farewell", "leave"])
    ];

    private readonly IGameThreadDispatcher _dispatcher;
    private readonly NpcDossierStore _dossierStore;
    private readonly ILogger _logger;
    private readonly Func<string?> _languageProvider;
    private readonly LonghouseGameplayHub? _gameplayHub;
    private readonly CampaignLedger? _ledger;
    private readonly CompanionAndWorldController? _companionController;
    private readonly IMemoryStore? _memoryStore;
    private readonly Func<double> _inGameDayProvider;
    private readonly Func<CerebrumConfig> _configSnapshotProvider;

    private readonly object _tradeModSync = new();
    private readonly Dictionary<string, IDisposable> _activeTradeModifiers = new(StringComparer.OrdinalIgnoreCase);

    public VanillaActionExecutor(
        IGameThreadDispatcher dispatcher,
        NpcDossierStore dossierStore,
        ILogger logger,
        Func<string?>? languageProvider = null,
        LonghouseGameplayHub? gameplayHub = null,
        CampaignLedger? ledger = null,
        CompanionAndWorldController? companionController = null,
        IMemoryStore? memoryStore = null,
        Func<double>? inGameDayProvider = null,
        Func<CerebrumConfig>? configSnapshotProvider = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _dossierStore = dossierStore ?? throw new ArgumentNullException(nameof(dossierStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _languageProvider = languageProvider ?? (() => "ru");
        _gameplayHub = gameplayHub;
        _ledger = ledger;
        _companionController = companionController;
        _memoryStore = memoryStore;
        _inGameDayProvider = inGameDayProvider ?? (() => 1.0);
        _configSnapshotProvider = configSnapshotProvider ?? (() => new CerebrumConfig { Language = _languageProvider() ?? "ru" });
    }

    public void ClearSessionModifiers()
    {
        lock (_tradeModSync)
        {
            foreach (IDisposable scope in _activeTradeModifiers.Values)
            {
                try
                {
                    scope.Dispose();
                }
                catch
                {
                    // Ignore scope dispose errors.
                }
            }

            _activeTradeModifiers.Clear();
        }
    }

    private static bool IsEphemeralNpcId(string? npcId) =>
        string.IsNullOrWhiteSpace(npcId) ||
        string.Equals(npcId.Trim(), "npc_unknown", StringComparison.OrdinalIgnoreCase);

    private string S(string key, params object[] args) =>
        CerebrumStrings.Get(_languageProvider(), key, args);

    public Task<ToolExecutionResult> ExecuteAsync(
        nint dialoguePtr,
        NpcProfile npc,
        ToolCallRequest toolCall,
        Action<string>? onPlayerNameRemembered = null,
        Action<string, int>? onProfileIntUpdated = null)
    {
        ArgumentNullException.ThrowIfNull(toolCall);

        if (string.Equals(toolCall.Name, ToolCallParser.RememberPlayerNameTool, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(ExecuteRememberPlayerName(npc, toolCall, onPlayerNameRemembered));
        }

        return _dispatcher.InvokeAsync(() => ExecuteOnGameThread(dialoguePtr, npc, toolCall, onProfileIntUpdated));
    }

    private ToolExecutionResult ExecuteRememberPlayerName(
        NpcProfile npc,
        ToolCallRequest toolCall,
        Action<string>? onPlayerNameRemembered)
    {
        if (!toolCall.Arguments.TryGetValue("name", out string? rawName) ||
            !ToolCallParser.ValidatePlayerName(rawName, out string sanitizedName))
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolInvalidPlayerName"));
        }

        try
        {
            _dossierStore.RecordIntroduction(npc.NpcId, sanitizedName);
            onPlayerNameRemembered?.Invoke(sanitizedName);
            _logger.Info($"[Cerebrum][Tool] remember_player_name: npc='{npc.NpcId}', name='{sanitizedName}'.");
            return new ToolExecutionResult(toolCall.Name, true, S("ToolRememberedName", sanitizedName));
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Tool] remember_player_name failed: {ex.Message}");
            return new ToolExecutionResult(toolCall.Name, false, S("ToolSaveNameError", ex.Message));
        }
    }

    private ToolExecutionResult ExecuteOnGameThread(
        nint dialoguePtr,
        NpcProfile npc,
        ToolCallRequest toolCall,
        Action<string, int>? onProfileIntUpdated)
    {
        if (dialoguePtr == 0)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolDialogueInactive"));
        }

        var dialogue = new UObject(dialoguePtr);
        if (!dialogue.IsValid)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolDialogueInvalid"));
        }

        try
        {
            return toolCall.Name.ToLowerInvariant() switch
            {
                ToolCallParser.AdjustAffectionTool => ExecuteAdjustIntProperty(
                    dialogue,
                    npc,
                    toolCall,
                    UeCompatibility.PropAffection,
                    minDelta: -10,
                    maxDelta: 10,
                    uiTextWidgetName: "txt_Affection",
                    onProfileIntUpdated: onProfileIntUpdated),
                ToolCallParser.AdjustMoodTool => ExecuteAdjustIntProperty(
                    dialogue,
                    npc,
                    toolCall,
                    UeCompatibility.PropMood,
                    minDelta: -15,
                    maxDelta: 15,
                    uiTextWidgetName: "txt_Mood",
                    onProfileIntUpdated: onProfileIntUpdated),
                ToolCallParser.TriggerVanillaReplyTool => ExecuteTriggerVanillaReply(dialogue, toolCall),
                ToolCallParser.GiveCoinsTool => ExecuteGiveCoins(npc, toolCall),
                ToolCallParser.RequestCoinsTool => ExecuteRequestCoins(npc, toolCall),
                ToolCallParser.GiveItemTool => ExecuteGiveItem(npc, toolCall),
                ToolCallParser.TakeItemTool => ExecuteTakeItem(npc, toolCall),
                ToolCallParser.CarryItemsTool => ExecuteCarryItems(npc, toolCall),
                ToolCallParser.ReturnCarriedItemsTool => ExecuteReturnCarriedItems(npc, toolCall, depositToStorage: false),
                ToolCallParser.UnloadCarriedItemsTool => ExecuteReturnCarriedItems(npc, toolCall, depositToStorage: true),
                ToolCallParser.BargainPriceTool => ExecuteBargain(npc, toolCall),
                ToolCallParser.FollowPlayerTool => ExecuteFollowPlayer(npc, toolCall),
                ToolCallParser.StopFollowingTool => ExecuteStopFollowing(npc, toolCall),
                ToolCallParser.LeadPlayerTool => ExecuteLeadPlayer(npc, toolCall),
                ToolCallParser.PlayEmoteTool => ExecutePlayEmote(npc, toolCall),
                ToolCallParser.CreateFavorQuestTool => ExecuteCreateFavorQuest(npc, toolCall),
                ToolCallParser.CompleteFavorQuestTool => ExecuteCompleteFavorQuest(npc, toolCall),
                ToolCallParser.AssignWorkplaceTool => ExecuteAssignWorkplace(npc, toolCall),
                ToolCallParser.SetProductionFocusTool => ExecuteSetProductionFocus(toolCall),
                ToolCallParser.TakeLoanTool => ExecuteTakeLoan(npc, toolCall),
                ToolCallParser.RepayLoanTool => ExecuteRepayLoan(npc, toolCall),
                ToolCallParser.ResolveIncidentTool => ExecuteResolveIncident(toolCall),
                ToolCallParser.ConditionalRecruitTool => ExecuteConditionalRecruit(npc, toolCall),
                ToolCallParser.MentorHeirTool => ExecuteMentorHeir(npc, toolCall),
                _ => new ToolExecutionResult(toolCall.Name, false, S("ToolUnknownAction", toolCall.Name))
            };
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Tool] Execution failed for '{toolCall.Name}': {ex.Message}");
            return new ToolExecutionResult(toolCall.Name, false, S("ToolExecutionError", ex.Message));
        }
    }

    private ToolExecutionResult ExecuteGiveCoins(NpcProfile npc, ToolCallRequest toolCall)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        if (!cfg.EnableInventoryAndCoinActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.Inventory is null || _ledger is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        if (!toolCall.Arguments.TryGetValue("amount", out string? rawAmt) ||
            !int.TryParse(rawAmt, NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount) ||
            amount <= 0)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolInvalidDelta"));
        }

        amount = Math.Clamp(amount, 1, 120);
        bool hasLiveNpcInv = npc.ActorPtr != 0 &&
                             _gameplayHub.NpcInventory is not null &&
                             _gameplayHub.NpcInventory.HasInventoryComponent(npc.ActorPtr);

        if (hasLiveNpcInv)
        {
            int npcBalance = _gameplayHub.NpcInventory!.GetNpcCoins(npc.ActorPtr);
            if (npcBalance < amount)
            {
                return new ToolExecutionResult(toolCall.Name, false, S("ToolCoinsInsufficient", amount, npcBalance));
            }

            if (!_gameplayHub.NpcInventory.TryRemoveNpcItem(npc.ActorPtr, "Coin", amount))
            {
                return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
            }

            if (!_gameplayHub.Inventory.TryAddPlayerCoins(amount))
            {
                _ = _gameplayHub.NpcInventory.TryAddNpcItem(npc.ActorPtr, "Coin", amount);
                return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
            }

            return new ToolExecutionResult(toolCall.Name, true, S("ToolCoinsGiven", amount));
        }

        if (_dossierStore.IsInitialized)
        {
            if (!_dossierStore.TrySpendNpcCoins(npc, amount, out int remaining))
            {
                return new ToolExecutionResult(toolCall.Name, false, S("ToolCoinsInsufficient", amount, remaining));
            }

            if (!_gameplayHub.Inventory.TryAddPlayerCoins(amount))
            {
                _dossierStore.AddNpcCoins(npc, amount);
                return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
            }

            return new ToolExecutionResult(toolCall.Name, true, S("ToolCoinsGiven", amount));
        }

        bool added = _gameplayHub.Inventory.TryAddPlayerCoins(amount);
        return new ToolExecutionResult(toolCall.Name, added, added ? S("ToolCoinsGiven", amount) : S("ActionFailed"));
    }

    private ToolExecutionResult ExecuteRequestCoins(NpcProfile npc, ToolCallRequest toolCall)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        if (!cfg.EnableInventoryAndCoinActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.Inventory is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        if (!toolCall.Arguments.TryGetValue("amount", out string? rawAmt) ||
            !int.TryParse(rawAmt, NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount) ||
            amount <= 0)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolInvalidDelta"));
        }

        amount = Math.Clamp(amount, 1, 1000);
        int balance = _gameplayHub.Inventory.GetPlayerCoins();
        if (balance < amount)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolCoinsInsufficient", amount, balance));
        }

        bool removed = _gameplayHub.Inventory.TryRemovePlayerCoins(amount);
        if (removed)
        {
            if (npc.ActorPtr != 0 &&
                _gameplayHub.NpcInventory is not null &&
                _gameplayHub.NpcInventory.HasInventoryComponent(npc.ActorPtr))
            {
                _ = _gameplayHub.NpcInventory.TryAddNpcItem(npc.ActorPtr, "Coin", amount);
            }
            else if (_dossierStore.IsInitialized)
            {
                _dossierStore.AddNpcCoins(npc, amount);
            }
        }

        return new ToolExecutionResult(toolCall.Name, removed, removed ? S("ToolCoinsTaken", amount) : S("ActionFailed"));
    }

    private ToolExecutionResult ExecuteGiveItem(NpcProfile npc, ToolCallRequest toolCall)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        if (!cfg.EnableInventoryAndCoinActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.Inventory is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string itemQuery = toolCall.Arguments.TryGetValue("item", out string? q) ? q : string.Empty;
        int count = toolCall.Arguments.TryGetValue("count", out string? cRaw) && int.TryParse(cRaw, out int pc) ? Math.Clamp(pc, 1, 10) : 1;

        ItemDefinition? def = _gameplayHub.ItemCatalog?.FindByNameOrAlias(itemQuery);
        string rowName = def?.RowName ?? itemQuery.Trim();
        string displayName = def?.DisplayName ?? rowName;

        if (npc.ActorPtr != 0 &&
            _gameplayHub.NpcInventory is not null &&
            _gameplayHub.NpcInventory.HasInventoryComponent(npc.ActorPtr))
        {
            bool transferred = _gameplayHub.Inventory.TryTransferItemBetweenPlayerAndNpc(
                npc.ActorPtr,
                rowName,
                count,
                playerToNpc: false);
            return new ToolExecutionResult(
                toolCall.Name,
                transferred,
                transferred ? S("ToolItemGiven", displayName, count) : S("ToolItemNotFound", displayName));
        }

        if (_dossierStore.IsInitialized &&
            !IsEphemeralNpcId(npc.NpcId))
        {
            if (!_dossierStore.TryConsumeNpcItem(npc, rowName, count, out string matchedRow))
            {
                return new ToolExecutionResult(toolCall.Name, false, S("ToolItemNotFound", displayName));
            }

            bool okVirtual = _gameplayHub.Inventory.TryGiveItemToPlayer(matchedRow, count);
            if (!okVirtual)
            {
                _dossierStore.AddNpcItem(npc, matchedRow, displayName, count);
            }

            return new ToolExecutionResult(
                toolCall.Name,
                okVirtual,
                okVirtual ? S("ToolItemGiven", displayName, count) : S("ToolItemNotFound", itemQuery));
        }

        bool ok = _gameplayHub.Inventory.TryGiveItemToPlayer(rowName, count);
        return new ToolExecutionResult(toolCall.Name, ok, ok ? S("ToolItemGiven", displayName, count) : S("ToolItemNotFound", itemQuery));
    }

    private ToolExecutionResult ExecuteTakeItem(NpcProfile npc, ToolCallRequest toolCall)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        if (!cfg.EnableInventoryAndCoinActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.Inventory is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string itemQuery = toolCall.Arguments.TryGetValue("item", out string? q) ? q : string.Empty;
        int count = toolCall.Arguments.TryGetValue("count", out string? cRaw) && int.TryParse(cRaw, out int pc) ? Math.Clamp(pc, 1, 30) : 1;

        ItemDefinition? def = _gameplayHub.ItemCatalog?.FindByNameOrAlias(itemQuery);
        string rowName = def?.RowName ?? itemQuery.Trim();
        string displayName = def?.DisplayName ?? rowName;

        if (_gameplayHub.Inventory.GetPlayerItemCount(rowName) < count)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolItemNotFound", displayName));
        }

        if (npc.ActorPtr != 0 &&
            _gameplayHub.NpcInventory is not null &&
            _gameplayHub.NpcInventory.HasInventoryComponent(npc.ActorPtr))
        {
            bool transferred = _gameplayHub.Inventory.TryTransferItemBetweenPlayerAndNpc(
                npc.ActorPtr,
                rowName,
                count,
                playerToNpc: true);
            return new ToolExecutionResult(
                toolCall.Name,
                transferred,
                transferred ? S("ToolItemTaken", displayName, count) : S("ToolItemNotFound", displayName));
        }

        bool ok = _gameplayHub.Inventory.TryTakeItemFromPlayer(rowName, count);
        if (ok && _dossierStore.IsInitialized && !IsEphemeralNpcId(npc.NpcId))
        {
            _dossierStore.AddNpcItem(npc, rowName, displayName, count);
        }

        return new ToolExecutionResult(toolCall.Name, ok, ok ? S("ToolItemTaken", displayName, count) : S("ToolItemNotFound", displayName));
    }

    private ToolExecutionResult ExecuteCarryItems(NpcProfile npc, ToolCallRequest toolCall)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        if (!cfg.EnableCompanionAndMovementActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.Inventory is null || _ledger is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string itemQuery = toolCall.Arguments.TryGetValue("item", out string? q) ? q : string.Empty;
        int count = toolCall.Arguments.TryGetValue("count", out string? cRaw) && int.TryParse(cRaw, out int pc) ? Math.Clamp(pc, 1, 50) : 1;

        ItemDefinition? def = _gameplayHub.ItemCatalog?.FindByNameOrAlias(itemQuery);
        string rowName = def?.RowName ?? itemQuery.Trim();
        string displayName = def?.DisplayName ?? rowName;
        float unitWeight = def?.WeightKg > 0f ? def.WeightKg : 1.0f;

        if (_gameplayHub.Inventory.GetPlayerItemCount(rowName) < count)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolItemNotFound", displayName));
        }

        if (!_ledger.AddCarriedItem(npc.NpcId, rowName, displayName, count, unitWeight, out float totalKg))
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolCarryOverweight", totalKg));
        }

        bool removed = _gameplayHub.Inventory.TryTakeItemFromPlayer(rowName, count);
        if (!removed)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolItemNotFound", displayName));
        }

        return new ToolExecutionResult(toolCall.Name, true, S("ToolCarryAdded", displayName, count));
    }

    private ToolExecutionResult ExecuteReturnCarriedItems(NpcProfile npc, ToolCallRequest toolCall, bool depositToStorage)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        if (!cfg.EnableCompanionAndMovementActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.Inventory is null || _ledger is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        IReadOnlyList<CarriedItemStack> stacks = _ledger.TakeAllCarriedItems(npc.NpcId);
        int returnedCount = 0;
        foreach (CarriedItemStack stack in stacks)
        {
            bool ok = depositToStorage
                ? (_gameplayHub.Inventory.TryDepositToPlayerVillageStorage(stack.RowName, stack.Count) ||
                   _gameplayHub.Inventory.TryGiveItemToPlayer(stack.RowName, stack.Count))
                : _gameplayHub.Inventory.TryGiveItemToPlayer(stack.RowName, stack.Count);
            if (ok)
            {
                returnedCount += stack.Count;
            }
        }

        string key = depositToStorage ? "ToolCarryUnloaded" : "ToolCarryReturned";
        return new ToolExecutionResult(toolCall.Name, stacks.Count > 0, S(key, returnedCount));
    }

    private ToolExecutionResult ExecuteBargain(NpcProfile npc, ToolCallRequest toolCall)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        if (!cfg.EnableInventoryAndCoinActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.Trade is null || _ledger is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        if (!toolCall.Arguments.TryGetValue("percent", out string? rawPct) ||
            !int.TryParse(rawPct, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct))
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolInvalidDelta"));
        }

        pct = Math.Clamp(pct, -25, 35);
        float buyMult = 1.0f + (pct / 100.0f);
        float sellMult = Math.Clamp(1.0f - (pct / 200.0f), 0.75f, 1.25f);
        double expires = _inGameDayProvider() + 1.0;

        _ledger.SetBargain(npc.NpcId, buyMult, sellMult, expires);

        lock (_tradeModSync)
        {
            if (_activeTradeModifiers.TryGetValue(npc.NpcId, out IDisposable? prev))
            {
                prev.Dispose();
            }

            _activeTradeModifiers[npc.NpcId] = _gameplayHub.Trade.SetTemporaryPriceModifier(buyMult, sellMult, npc.ActorPtr);
        }

        string sign = pct >= 0 ? "+" : string.Empty;
        return new ToolExecutionResult(toolCall.Name, true, S("ToolBargainApplied", $"{sign}{pct}"));
    }

    private ToolExecutionResult ExecuteFollowPlayer(NpcProfile npc, ToolCallRequest toolCall)
    {
        CerebrumConfig cfg = _configSnapshotProvider();
        if (!cfg.EnableCompanionAndMovementActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_companionController is null || npc.ActorPtr == 0)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string rawMode = toolCall.Arguments.TryGetValue("mode", out string? m) ? m.ToLowerInvariant() : "follow";
        CompanionFollowMode mode = rawMode switch
        {
            "hunt" => CompanionFollowMode.Hunt,
            "guard" => CompanionFollowMode.Guard,
            _ => CompanionFollowMode.Follow
        };

        bool ok = _companionController.StartCompanion(npc.ActorPtr, npc.NpcId, npc.DisplayName, mode);
        if (!ok)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string msg = mode == CompanionFollowMode.Hunt || mode == CompanionFollowMode.Guard
            ? S("ToolHuntStarted", npc.DisplayName)
            : S("ToolFollowStarted", npc.DisplayName, rawMode);
        return new ToolExecutionResult(toolCall.Name, true, msg);
    }

    private ToolExecutionResult ExecuteStopFollowing(NpcProfile npc, ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableCompanionAndMovementActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        _companionController?.StopAllActors();
        return new ToolExecutionResult(toolCall.Name, true, S("ToolFollowStopped", npc.DisplayName));
    }

    private ToolExecutionResult ExecuteLeadPlayer(NpcProfile npc, ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableCompanionAndMovementActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_companionController is null || npc.ActorPtr == 0)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string target = toolCall.Arguments.TryGetValue("target", out string? t) ? t : string.Empty;
        bool ok = _companionController.StartGuiding(npc.ActorPtr, npc.DisplayName, target, out _);
        return new ToolExecutionResult(
            toolCall.Name,
            ok,
            ok ? S("ToolGuideStarted", npc.DisplayName, target) : S("ToolGuideNotFound", target));
    }

    private ToolExecutionResult ExecutePlayEmote(NpcProfile npc, ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableCompanionAndMovementActions)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.NpcAnimation is null || npc.ActorPtr == 0)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        if (_gameplayHub.NpcAnimation.IsUsingFurnitureOrWorkstation(npc.ActorPtr))
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string raw = toolCall.Arguments.TryGetValue("emote", out string? e) ? e.Trim().ToLowerInvariant() : "nod";
        NpcEmoteKind kind = raw switch
        {
            "wave" => NpcEmoteKind.Wave,
            "shake_head" => NpcEmoteKind.ShakeHead,
            "cheer" => NpcEmoteKind.Cheer,
            "laugh" => NpcEmoteKind.Laugh,
            "shrug" => NpcEmoteKind.Shrug,
            "point" => NpcEmoteKind.Point,
            "bow" => NpcEmoteKind.Bow,
            "clap" => NpcEmoteKind.Clap,
            _ => NpcEmoteKind.Nod
        };

        bool ok = _gameplayHub.NpcAnimation.PlayEmote(npc.ActorPtr, kind);
        return new ToolExecutionResult(toolCall.Name, ok, ok ? S("ToolEmotePlayed", npc.DisplayName, raw) : S("ActionFailed"));
    }

    private ToolExecutionResult ExecuteCreateFavorQuest(NpcProfile npc, ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableDynamicQuestsAndLoans)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_ledger is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string itemQuery = toolCall.Arguments.TryGetValue("item", out string? q) ? q : string.Empty;
        int count = toolCall.Arguments.TryGetValue("count", out string? cRaw) && int.TryParse(cRaw, out int pc) ? pc : 5;
        int reward = toolCall.Arguments.TryGetValue("reward_coins", out string? rRaw) && int.TryParse(rRaw, out int pr) ? pr : 40;
        int days = toolCall.Arguments.TryGetValue("days", out string? dRaw) && int.TryParse(dRaw, out int pd) ? pd : 2;

        ItemDefinition? def = _gameplayHub?.ItemCatalog?.FindByNameOrAlias(itemQuery);
        string rowName = def?.RowName ?? itemQuery.Trim();
        string displayName = def?.DisplayName ?? rowName;

        var svc = new FavorQuestService(_ledger);
        FavorQuestRecord favor = svc.CreateFavor(npc.NpcId, npc.DisplayName, rowName, displayName, count, reward, days, _inGameDayProvider());
        return new ToolExecutionResult(toolCall.Name, true, S("ToolFavorCreated", favor.ItemDisplayName, favor.RequiredCount, favor.RewardCoins, favor.RewardReputation));
    }

    private ToolExecutionResult ExecuteCompleteFavorQuest(NpcProfile npc, ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableDynamicQuestsAndLoans)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_ledger is null || _gameplayHub?.Inventory is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        FavorQuestRecord? active = _ledger.GetActiveFavorForNpc(npc.NpcId);
        if (active is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        if (_gameplayHub.Inventory.GetPlayerItemCount(active.ItemRowName) < active.RequiredCount)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFavorMissingItems", active.ItemDisplayName, active.RequiredCount));
        }

        if (!_gameplayHub.Inventory.TryTakeItemFromPlayer(active.ItemRowName, active.RequiredCount))
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFavorMissingItems", active.ItemDisplayName, active.RequiredCount));
        }

        FavorQuestRecord? completed = new FavorQuestService(_ledger).TryCompleteFavor(npc.NpcId);
        if (completed is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        _ = _gameplayHub.Inventory.TryAddPlayerCoins(completed.RewardCoins);
        _ = _gameplayHub.Village?.AddDynastyReputation(completed.RewardReputation);
        _memoryStore?.AddMemoryFact(
            npc.NpcId,
            $"favor_{completed.QuestId}",
            $"Player completed favor: delivered {completed.ItemDisplayName} x{completed.RequiredCount}.",
            importance: 8,
            recordedDay: _inGameDayProvider());

        return new ToolExecutionResult(toolCall.Name, true, S("ToolFavorCompleted", completed.RewardCoins, completed.RewardReputation));
    }

    private ToolExecutionResult ExecuteAssignWorkplace(NpcProfile npc, ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableDynamicQuestsAndLoans)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.Village is null || npc.ActorPtr == 0)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string query = toolCall.Arguments.TryGetValue("building", out string? b) ? b.Trim() : string.Empty;
        VillageOverviewSnapshot overview = _gameplayHub.Village.GetPlayerVillageOverview();
        VillageBuildingInfo? target = overview.Buildings.FirstOrDefault(
            x => x.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 x.BuildingType.Contains(query, StringComparison.OrdinalIgnoreCase));

        if (target is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolGuideNotFound", query));
        }

        bool ok = _gameplayHub.Village.AssignVillagerToWorkplace(npc.ActorPtr, target.ActorPtr);
        return new ToolExecutionResult(toolCall.Name, ok, ok ? S("ToolWorkplaceAssigned", npc.DisplayName, target.Name) : S("ActionFailed"));
    }

    private ToolExecutionResult ExecuteSetProductionFocus(ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableDynamicQuestsAndLoans)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.Village is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string bQuery = toolCall.Arguments.TryGetValue("building", out string? b) ? b.Trim() : string.Empty;
        string itemQuery = toolCall.Arguments.TryGetValue("item", out string? i) ? i.Trim() : string.Empty;
        float intensity = toolCall.Arguments.TryGetValue("intensity", out string? ir) && float.TryParse(ir, out float pi) ? Math.Clamp(pi, 0f, 100f) : 80f;

        VillageOverviewSnapshot overview = _gameplayHub.Village.GetPlayerVillageOverview();
        VillageBuildingInfo? target = overview.Buildings.FirstOrDefault(
            x => x.Name.Contains(bQuery, StringComparison.OrdinalIgnoreCase) ||
                 x.BuildingType.Contains(bQuery, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolGuideNotFound", bQuery));
        }

        ItemDefinition? def = _gameplayHub.ItemCatalog?.FindByNameOrAlias(itemQuery);
        string recipeId = def?.RowName ?? itemQuery;
        bool ok = _gameplayHub.Village.SetBuildingProductionFocus(target.ActorPtr, recipeId, intensity);
        return new ToolExecutionResult(toolCall.Name, ok, ok ? S("ToolProductionUpdated", target.Name, def?.DisplayName ?? recipeId, (int)intensity) : S("ActionFailed"));
    }

    private ToolExecutionResult ExecuteTakeLoan(NpcProfile npc, ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableDynamicQuestsAndLoans)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_ledger is null || _gameplayHub?.Inventory is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        int amount = toolCall.Arguments.TryGetValue("amount", out string? aRaw) && int.TryParse(aRaw, out int pa) ? pa : 100;
        int pct = toolCall.Arguments.TryGetValue("interest_percent", out string? pRaw) && int.TryParse(pRaw, out int pp) ? pp : 20;

        var loanSvc = new LoanService(_ledger);
        if (!loanSvc.TryIssueLoan(npc.NpcId, npc.DisplayName, amount, pct, _inGameDayProvider(), out LoanRecord? loan, out string? refusalKey) || loan is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S(refusalKey ?? "ActionFailed"));
        }

        bool paid = _gameplayHub.Inventory.TryAddPlayerCoins(loan.Principal);
        return new ToolExecutionResult(toolCall.Name, paid, paid ? S("ToolLoanIssued", loan.Principal, loan.AmountDue, (int)Math.Ceiling(loan.DueDay)) : S("ActionFailed"));
    }

    private ToolExecutionResult ExecuteRepayLoan(NpcProfile npc, ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableDynamicQuestsAndLoans)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_ledger is null || _gameplayHub?.Inventory is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        LoanRecord? active = _ledger.GetActiveLoanForNpc(npc.NpcId);
        if (active is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        int balance = _gameplayHub.Inventory.GetPlayerCoins();
        if (balance < active.AmountDue)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolCoinsInsufficient", active.AmountDue, balance));
        }

        if (!_gameplayHub.Inventory.TryRemovePlayerCoins(active.AmountDue))
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        _ = _ledger.RepayLoan(npc.NpcId);
        return new ToolExecutionResult(toolCall.Name, true, S("ToolLoanRepaid", active.AmountDue));
    }

    private ToolExecutionResult ExecuteResolveIncident(ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableDynamicQuestsAndLoans)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_ledger is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        VillageIncidentRecord? resolved = _ledger.ResolveIncident();
        if (resolved is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolNoActiveIncident"));
        }

        string verdict = toolCall.Arguments.TryGetValue("verdict", out string? v) ? v.ToLowerInvariant() : "reprimand";
        int repDelta = verdict switch
        {
            "forgive" => 15,
            "fine" => 25,
            _ => 20
        };

        _ = _gameplayHub?.Village?.AddDynastyReputation(repDelta);
        if (verdict == "fine")
        {
            _ = _gameplayHub?.Inventory?.TryAddPlayerCoins(50);
        }

        return new ToolExecutionResult(toolCall.Name, true, S("ToolIncidentResolved", verdict));
    }

    private ToolExecutionResult ExecuteConditionalRecruit(NpcProfile npc, ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableDynamicQuestsAndLoans)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_gameplayHub?.Npc is null || npc.ActorPtr == 0)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        bool ok = _gameplayHub.Npc.RecruitToPlayerVillage(npc.ActorPtr);
        return new ToolExecutionResult(toolCall.Name, ok, ok ? S("ToolRecruitSuccess", npc.DisplayName) : S("ToolRecruitFailed", npc.DisplayName));
    }

    private ToolExecutionResult ExecuteMentorHeir(NpcProfile npc, ToolCallRequest toolCall)
    {
        if (!_configSnapshotProvider().EnableSocialAndProactiveEvents)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolFeatureDisabled"));
        }

        if (_ledger is null)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ActionFailed"));
        }

        string skillRaw = toolCall.Arguments.TryGetValue("skill", out string? s) ? s : "survival";
        string trait = toolCall.Arguments.TryGetValue("trait", out string? t) ? t : "curious";

        var heirSvc = new HeirUpbringingService(_ledger);
        if (!heirSvc.TryMentor(skillRaw, trait, _inGameDayProvider(), out HeirUpbringingRecord updated))
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolHeirCooldown"));
        }

        if (npc.ActorPtr != 0 && _gameplayHub?.Npc is not null)
        {
            PlayerSkillType skillEnum = HeirUpbringingService.NormalizeSkill(skillRaw) switch
            {
                "Extraction" => PlayerSkillType.Extraction,
                "Hunting" => PlayerSkillType.Hunting,
                "Farming" => PlayerSkillType.Farming,
                "Diplomacy" => PlayerSkillType.Diplomacy,
                "Survival" => PlayerSkillType.Survival,
                _ => PlayerSkillType.Production
            };

            float points = updated.SkillPoints.TryGetValue(skillEnum.ToString(), out float p) ? p : 25f;
            _ = _gameplayHub.Npc.SetNpcSkillProgress(npc.ActorPtr, skillEnum, points);
        }

        return new ToolExecutionResult(toolCall.Name, true, S("ToolHeirMentored", HeirUpbringingService.NormalizeSkill(skillRaw), trait));
    }

    private ToolExecutionResult ExecuteAdjustIntProperty(
        UObject dialogue,
        NpcProfile npc,
        ToolCallRequest toolCall,
        string propertyName,
        int minDelta,
        int maxDelta,
        string uiTextWidgetName,
        Action<string, int>? onProfileIntUpdated)
    {
        if (!toolCall.Arguments.TryGetValue("delta", out string? rawDelta) ||
            !int.TryParse(rawDelta, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta))
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolInvalidDelta"));
        }

        delta = Math.Clamp(delta, minDelta, maxDelta);
        string reason = toolCall.Arguments.TryGetValue("reason", out string? r) ? r : string.Empty;
        bool isAffection = string.Equals(propertyName, UeCompatibility.PropAffection, StringComparison.OrdinalIgnoreCase);

        int currentValue;
        bool wrote = false;

        if (npc.ActorPtr != 0 && _gameplayHub?.Npc is not null)
        {
            NpcSnapshot? liveSnap = _gameplayHub.Npc.GetFromActor(npc.ActorPtr);
            currentValue = isAffection
                ? (liveSnap?.Affection ?? npc.Affection)
                : (liveSnap?.Mood ?? npc.Mood);
            int targetValue = isAffection
                ? Math.Clamp(currentValue + delta, 0, 100)
                : Math.Clamp(currentValue + delta, -100, 100);

            wrote = isAffection
                ? _gameplayHub.Npc.SetAffection(npc.ActorPtr, targetValue)
                : _gameplayHub.Npc.SetMood(npc.ActorPtr, targetValue);
        }
        else
        {
            UObject? target = null;
            if (dialogue.TryGetProperty<int>(propertyName, out currentValue))
            {
                target = dialogue;
            }
            else
            {
                UObject? npcObj = dialogue.GetObjectProperty(UeCompatibility.PropNpcReference);
                if (npcObj != null && npcObj.IsValid && npcObj.TryGetProperty<int>(propertyName, out currentValue))
                {
                    target = npcObj;
                }
                else
                {
                    currentValue = isAffection ? npc.Affection : npc.Mood;
                }
            }

            int targetValue = isAffection
                ? Math.Clamp(currentValue + delta, 0, 100)
                : Math.Clamp(currentValue + delta, -100, 100);
            wrote = target != null && target.TrySetProperty(propertyName, targetValue);
        }

        int newValue = isAffection
            ? Math.Clamp(currentValue + delta, 0, 100)
            : Math.Clamp(currentValue + delta, -100, 100);

        if (_dossierStore.IsInitialized && !IsEphemeralNpcId(npc.NpcId))
        {
            _dossierStore.UpdateAffectionAndMood(
                npc,
                affection: isAffection ? newValue : null,
                mood: isAffection ? null : newValue);
        }

        onProfileIntUpdated?.Invoke(propertyName, newValue);
        if (!wrote)
        {
            try
            {
                UObject? textWidget = dialogue.GetObjectProperty(uiTextWidgetName);
                if (textWidget != null && textWidget.IsValid)
                {
                    textWidget.SetWidgetText($"{newValue}%");
                }
            }
            catch (Exception ex)
            {
                _logger.Debug($"[Cerebrum][Tool] Optional UI update '{uiTextWidgetName}' skipped: {ex.Message}");
            }
        }

        bool success = wrote || (_dossierStore.IsInitialized && !IsEphemeralNpcId(npc.NpcId));
        _logger.Info(
            $"[Cerebrum][Tool] {toolCall.Name}: npc='{npc.NpcId}', {propertyName} {currentValue} -> {newValue} " +
            $"(delta={delta:+#;-#;0}, wroteUe={wrote}, reason='{reason}').");

        string sign = delta >= 0 ? "+" : string.Empty;
        return new ToolExecutionResult(toolCall.Name, success, $"{propertyName}: {sign}{delta} ({newValue})");
    }

    private ToolExecutionResult ExecuteTriggerVanillaReply(UObject dialogue, ToolCallRequest toolCall)
    {
        if (!toolCall.Arguments.TryGetValue("reply_hint", out string? hint) || string.IsNullOrWhiteSpace(hint))
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolMissingReplyHint"));
        }

        UObject? vbox = dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseVerticalBox);
        if (vbox == null || !vbox.IsValid)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolReplyBoxNotFound"));
        }

        int count = GetChildrenCount(vbox);
        if (count <= 0)
        {
            return new ToolExecutionResult(toolCall.Name, false, S("ToolReplyBoxEmpty"));
        }

        string normalizedHint = hint.Trim().ToLowerInvariant();
        string[] searchTokens = ResolveSearchTokens(normalizedHint);

        UObject? matchedReply = null;
        string? matchedText = null;
        var availableTexts = new List<string>(count);

        for (int i = 0; i < count; i++)
        {
            nint childPtr = GetChildAt(vbox, i);
            if (childPtr == 0)
            {
                continue;
            }

            var replyWidget = new UObject(childPtr);
            if (!replyWidget.IsValid)
            {
                continue;
            }

            UObject? textBlock = replyWidget.GetObjectProperty("TextBlock");
            string? text = textBlock?.GetWidgetText();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            string trimmed = text.Trim();
            availableTexts.Add(trimmed);

            string lowerText = trimmed.ToLowerInvariant();
            if (matchedReply == null &&
                (lowerText.Contains(normalizedHint, StringComparison.OrdinalIgnoreCase) ||
                 searchTokens.Any(tok => lowerText.Contains(tok, StringComparison.OrdinalIgnoreCase))))
            {
                matchedReply = replyWidget;
                matchedText = trimmed;
            }
        }

        if (matchedReply == null)
        {
            _logger.Info(
                $"[Cerebrum][Tool] trigger_vanilla_reply: no vanilla reply matched hint='{hint}' among {count} replies. " +
                $"Available=[{string.Join(" | ", availableTexts)}]");
            return new ToolExecutionResult(toolCall.Name, false, S("ToolReplyNoMatch", hint));
        }

        bool clicked = matchedReply.InvokeNoParams(UeCompatibility.SimulateClickFunction);
        if (!clicked)
        {
            UObject? innerBtn = matchedReply.GetObjectProperty("Button_52");
            if (innerBtn != null && innerBtn.IsValid)
            {
                clicked = innerBtn.InvokeNoParams(UeCompatibility.SimulateClickFunction);
            }
        }

        _logger.Info(
            $"[Cerebrum][Tool] trigger_vanilla_reply: hint='{hint}', matched='{matchedText}', clicked={clicked}.");

        string displayMatched = matchedText ?? hint;
        return new ToolExecutionResult(
            toolCall.Name,
            clicked,
            clicked ? S("ToolReplySelected", displayMatched) : S("ToolReplyClickFailed", displayMatched));
    }

    private static string[] ResolveSearchTokens(string normalizedHint)
    {
        foreach ((_, string[] keywords) in ReplyHintSynonyms)
        {
            if (keywords.Any(k => normalizedHint.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                return keywords;
            }
        }

        return [normalizedHint];
    }

    private static unsafe int GetChildrenCount(UObject panel)
    {
        UFunction? fn = panel.GetClass()?.FindFunction("GetChildrenCount");
        if (fn == null || !fn.IsValid)
        {
            return 0;
        }

        var fnStruct = new UClass(fn.Address);
        if (!fnStruct.TryGetPropertyOffset("ReturnValue", out int offReturn, out _) || offReturn + sizeof(int) > 64)
        {
            return 0;
        }

        byte* buf = stackalloc byte[64];
        new Span<byte>(buf, 64).Clear();
        panel.ProcessEvent(fn, (nint)buf);
        return *(int*)(buf + offReturn);
    }

    private static unsafe nint GetChildAt(UObject panel, int index)
    {
        UFunction? fn = panel.GetClass()?.FindFunction("GetChildAt");
        if (fn == null || !fn.IsValid)
        {
            return 0;
        }

        var fnStruct = new UClass(fn.Address);
        if (!fnStruct.TryGetPropertyOffset("Index", out int offIndex, out _) ||
            !fnStruct.TryGetPropertyOffset("ReturnValue", out int offReturn, out _))
        {
            return 0;
        }

        if (Math.Max(offIndex + sizeof(int), offReturn + IntPtr.Size) > 64)
        {
            return 0;
        }

        byte* buf = stackalloc byte[64];
        new Span<byte>(buf, 64).Clear();
        *(int*)(buf + offIndex) = index;
        panel.ProcessEvent(fn, (nint)buf);
        return *(nint*)(buf + offReturn);
    }
}
