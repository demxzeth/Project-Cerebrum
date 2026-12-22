using System.Diagnostics;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Gameplay;
using Cerebrum.Core.Memory;
using Longhouse.Core;
using Longhouse.Game;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Cerebrum.Mod.Gameplay;

/// <summary>
/// Resolves all 14 <c>Longhouse.Game</c> services from <see cref="IServiceProvider"/>
/// and captures live player, village, environment, inventory, and social context snapshots.
/// </summary>
public sealed class LonghouseGameplayHub
{
    private readonly ILogger _logger;

    public IPlayerService? Player { get; }
    public IItemCatalogService? ItemCatalog { get; }
    public IInventoryService? Inventory { get; }
    public INpcInventoryService? NpcInventory { get; }
    public ITradeService? Trade { get; }
    public INpcService? Npc { get; }
    public INpcNavigationService? NpcNavigation { get; }
    public INpcCombatSupportService? NpcCombatSupport { get; }
    public INpcAnimationService? NpcAnimation { get; }
    public IVillageService? Village { get; }
    public IDialogueUiService? DialogueUi { get; }
    public IWorldSpeechBubbleService? WorldSpeechBubble { get; }
    public IWorldEnvironmentService? WorldEnvironment { get; }
    public ICrimeService? Crime { get; }
    public IGameChatService? GameChat { get; }

    public LonghouseGameplayHub(IServiceProvider services, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;

        Player = services.GetService(typeof(IPlayerService)) as IPlayerService;
        ItemCatalog = services.GetService(typeof(IItemCatalogService)) as IItemCatalogService;
        Inventory = services.GetService(typeof(IInventoryService)) as IInventoryService;
        NpcInventory = services.GetService(typeof(INpcInventoryService)) as INpcInventoryService;
        Trade = services.GetService(typeof(ITradeService)) as ITradeService;
        Npc = services.GetService(typeof(INpcService)) as INpcService;
        NpcNavigation = services.GetService(typeof(INpcNavigationService)) as INpcNavigationService;
        NpcCombatSupport = services.GetService(typeof(INpcCombatSupportService)) as INpcCombatSupportService;
        NpcAnimation = services.GetService(typeof(INpcAnimationService)) as INpcAnimationService;
        Village = services.GetService(typeof(IVillageService)) as IVillageService;
        DialogueUi = services.GetService(typeof(IDialogueUiService)) as IDialogueUiService;
        WorldSpeechBubble = services.GetService(typeof(IWorldSpeechBubbleService)) as IWorldSpeechBubbleService;
        WorldEnvironment = services.GetService(typeof(IWorldEnvironmentService)) as IWorldEnvironmentService;
        Crime = services.GetService(typeof(ICrimeService)) as ICrimeService;
        GameChat = services.GetService(typeof(IGameChatService)) as IGameChatService;

        try
        {
            int refreshed = ItemCatalog?.RefreshFromDataTable() ?? 0;
            logger.Info(
                $"[Cerebrum][Longhouse.Game] Wired domain services: Player={Player != null}, Inventory={Inventory != null}, NpcInventory={NpcInventory != null}, " +
                $"Npc={Npc != null}, Nav={NpcNavigation != null}, Combat={NpcCombatSupport != null}, Anim={NpcAnimation != null}, " +
                $"Village={Village != null}, Bubble={WorldSpeechBubble != null}, Env={WorldEnvironment != null}, Chat={GameChat != null}, CatalogItems={refreshed}.");
        }
        catch (Exception ex)
        {
            logger.Warn($"[Cerebrum][Longhouse.Game] ItemCatalog initial refresh skipped: {ex.Message}");
        }
    }

    public WorldContext BuildLiveWorldContext(WorldContext current)
    {
        try
        {
            GameDateTime? dt = WorldEnvironment?.GetDateTime();
            WeatherSnapshot? weather = WorldEnvironment?.GetWeather();

            string? timeOfDay = dt is not null
                ? $"{dt.Hour:00}:{dt.Minute:00} ({dt.TimeOfDayLabel})"
                : current.TimeOfDay;

            string? weatherLabel = weather is not null
                ? FormatLocalizedWeather(weather, dt, current.Weather)
                : current.Weather;

            return current with
            {
                Season = dt?.Season.ToString() ?? current.Season,
                Year = dt?.Year ?? current.Year,
                Day = dt?.Day ?? current.Day,
                TimeOfDay = timeOfDay,
                Weather = weatherLabel,
                RegionName = WorldEnvironment?.GetCurrentMapRegion() ?? current.RegionName
            };
        }
        catch
        {
            return current;
        }
    }

    private static string FormatLocalizedWeather(WeatherSnapshot weather, GameDateTime? dt, string? fallback)
    {
        bool isDaytime = dt is null || (dt.Hour >= 6 && dt.Hour < 20);
        string kindLabel = weather.Kind switch
        {
            WeatherKind.Clear => isDaytime ? "Солнечно / Sunny" : "Ясно / Clear",
            WeatherKind.Cloudy => "Облачно / Cloudy",
            WeatherKind.Overcast => "Пасмурно / Overcast",
            WeatherKind.Fog => "Туман / Fog",
            WeatherKind.Rain => "Дождь / Rain",
            WeatherKind.Storm => "Гроза / Storm",
            WeatherKind.Snow => "Снег / Snow",
            _ => string.IsNullOrWhiteSpace(fallback) ? weather.Kind.ToString() : fallback
        };
        return $"{kindLabel} ({weather.TemperatureCelsius:0.#}°C)";
    }

    public NpcProfile EnrichNpcProfile(NpcProfile extracted, nint dialoguePtr)
    {
        if (Npc is null || dialoguePtr == 0)
        {
            return extracted;
        }

        try
        {
            NpcSnapshot? snap = Npc.GetFromDialogue(dialoguePtr);
            if (snap is null)
            {
                return extracted;
            }

            string rawId = !string.IsNullOrWhiteSpace(snap.PersistentNpcId)
                ? snap.PersistentNpcId
                : extracted.NpcId;
            string effectiveName = !string.IsNullOrWhiteSpace(snap.DisplayName)
                ? snap.DisplayName
                : extracted.DisplayName;
            string effectiveId = NpcDossierStore.BuildReadableNpcId(rawId, effectiveName);
            string effectiveRole = !string.IsNullOrWhiteSpace(snap.Role) && !IsRawUeActorName(snap.Role)
                ? snap.Role
                : (!string.IsNullOrWhiteSpace(extracted.RoleOrOccupation) && !IsRawUeActorName(extracted.RoleOrOccupation)
                    ? extracted.RoleOrOccupation
                    : "Villager");
            string effectiveVillage = !string.IsNullOrWhiteSpace(snap.VillageName)
                ? snap.VillageName
                : extracted.Settlement;

            if (string.IsNullOrWhiteSpace(effectiveVillage) ||
                string.Equals(effectiveVillage, "Valley", StringComparison.OrdinalIgnoreCase) ||
                (!snap.IsPlayerVillager && string.Equals(effectiveVillage, "Player Village", StringComparison.OrdinalIgnoreCase)))
            {
                string? nearestSettlement = WorldEnvironment?.ResolveNearestSettlement(snap.Location)
                    ?? WorldEnvironment?.GetCurrentPlayerSettlement();
                if (!string.IsNullOrWhiteSpace(nearestSettlement))
                {
                    effectiveVillage = nearestSettlement;
                }
            }

            bool isMerchant = snap.IsMerchant || (DialogueUi?.IsMerchantDialogue(dialoguePtr) == true);
            if (isMerchant &&
                (string.IsNullOrWhiteSpace(effectiveRole) ||
                 string.Equals(effectiveRole, "Villager", StringComparison.OrdinalIgnoreCase)))
            {
                effectiveRole = "Merchant / Trader";
            }

            bool isRoyalHerald =
                effectiveName.Contains("Herald", StringComparison.OrdinalIgnoreCase) ||
                effectiveName.Contains("Вестник", StringComparison.OrdinalIgnoreCase) ||
                effectiveName.Contains("Королевск", StringComparison.OrdinalIgnoreCase) ||
                effectiveRole.Contains("Herald", StringComparison.OrdinalIgnoreCase) ||
                effectiveRole.Contains("Вестник", StringComparison.OrdinalIgnoreCase) ||
                effectiveRole.Contains("Королевск", StringComparison.OrdinalIgnoreCase);

            int? effectiveAge = DecodeDefensiveAge(snap.Age, extracted.Age);

            bool isChild = effectiveAge is > 0 and <= 17 &&
                (string.Equals(extracted.FamilyRelation, "Child", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(extracted.FamilyRelation, "Son", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(extracted.FamilyRelation, "Daughter", StringComparison.OrdinalIgnoreCase));

            bool isSpouse =
                string.Equals(extracted.FamilyRelation, "Spouse", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extracted.FamilyRelation, "Wife", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extracted.FamilyRelation, "Husband", StringComparison.OrdinalIgnoreCase);

            string? partnerName = !string.IsNullOrWhiteSpace(snap.PartnerName)
                ? snap.PartnerName
                : extracted.PartnerName;
            IReadOnlyList<string>? childrenNames = snap.ChildrenNames is { Count: > 0 }
                ? snap.ChildrenNames
                : extracted.ChildrenNames;
            IReadOnlyDictionary<string, int>? skills = ExtractNpcSkills(snap) ?? extracted.Skills;

            bool isSameVillageAsPlayer = false;
            string? playerNameFromService = null;
            string? playerVillageName = null;
            try
            {
                playerVillageName = Village?.GetPlayerVillageOverview()?.VillageName;
                if (!string.IsNullOrWhiteSpace(playerVillageName) &&
                    !string.IsNullOrWhiteSpace(effectiveVillage) &&
                    string.Equals(effectiveVillage.Trim(), playerVillageName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    isSameVillageAsPlayer = true;
                }

                playerNameFromService = Player?.GetSnapshot()?.Name;
            }
            catch
            {
                // Ignore transient service query failures.
            }

            if (snap.IsPlayerVillager && string.IsNullOrWhiteSpace(effectiveVillage))
            {
                effectiveVillage = !string.IsNullOrWhiteSpace(playerVillageName)
                    ? playerVillageName.Trim()
                    : "Player Village";
            }

            bool knowsPlayerName = extracted.KnowsPlayerName || snap.IsPlayerVillager || isSameVillageAsPlayer;
            string? cleanExistingName = !string.IsNullOrWhiteSpace(extracted.KnownPlayerName) && !IsRawUeActorName(extracted.KnownPlayerName)
                ? extracted.KnownPlayerName.Trim()
                : null;
            string? cleanServiceName = !string.IsNullOrWhiteSpace(playerNameFromService) && !IsRawUeActorName(playerNameFromService)
                ? playerNameFromService.Trim()
                : null;
            string? knownPlayerName = cleanExistingName ?? (knowsPlayerName ? cleanServiceName : null);

            bool isPregnant = snap.IsPregnant || extracted.IsPregnant;
            string? pregnantFamilyMemberName = snap.IsPartnerPregnant
                ? (!string.IsNullOrWhiteSpace(snap.PregnantRelativeName) ? snap.PregnantRelativeName : partnerName)
                : (snap.PregnantRelativeName ?? extracted.PregnantFamilyMemberName);

            return extracted with
            {
                NpcId = effectiveId,
                DisplayName = effectiveName,
                RoleOrOccupation = effectiveRole,
                Settlement = effectiveVillage,
                Age = effectiveAge,
                Gender = snap.Gender != NpcGender.Unknown ? snap.Gender.ToString() : extracted.Gender,
                Affection = snap.Affection != 0 ? snap.Affection : extracted.Affection,
                Mood = snap.Mood != 0 ? snap.Mood : extracted.Mood,
                PersonalityHint = extracted.PersonalityHint is not null && extracted.PersonalityHint.Contains("Snob", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : extracted.PersonalityHint,
                KnowsPlayerName = knowsPlayerName,
                KnownPlayerName = knownPlayerName,
                ActorPtr = snap.ActorPtr,
                IsPlayerVillager = snap.IsPlayerVillager,
                IsSpouse = isSpouse || extracted.IsSpouse,
                IsChild = isChild || extracted.IsChild,
                PartnerName = partnerName,
                ChildrenNames = childrenNames,
                Skills = skills,
                IsMerchant = isMerchant || extracted.IsMerchant,
                IsRoyalHerald = isRoyalHerald || extracted.IsRoyalHerald,
                IsPregnant = isPregnant,
                PregnantFamilyMemberName = pregnantFamilyMemberName
            };
        }
        catch
        {
            return extracted;
        }
    }

    private static IReadOnlyDictionary<string, int>? ExtractNpcSkills(NpcSnapshot snap)
    {
        var result = new Dictionary<string, int>(6, StringComparer.OrdinalIgnoreCase);

        if (snap.Skills is { Count: > 0 })
        {
            foreach ((PlayerSkillType skillType, float rawLevel) in snap.Skills)
            {
                if (float.IsFinite(rawLevel) && rawLevel > 0f)
                {
                    result[skillType.ToString()] = Math.Clamp((int)MathF.Round(rawLevel), 1, 10);
                }
            }
        }

        if (result.Count > 0 || snap.ActorPtr == 0)
        {
            return result.Count > 0 ? result : null;
        }

        try
        {
            var actor = new UObject(snap.ActorPtr);
            if (!actor.IsValid)
            {
                return null;
            }

            UObject statsComp = actor.GetObjectProperty("BP_CharacterStatsComponent")
                ?? actor.GetObjectProperty("CharacterStatsComponent")
                ?? actor;

            UFunction? getLevelFn = statsComp.GetClass()?.FindFunction("GetSkillActualLevel");
            ReadOnlySpan<PlayerSkillType> skillOrder =
            [
                PlayerSkillType.Extraction,
                PlayerSkillType.Hunting,
                PlayerSkillType.Farming,
                PlayerSkillType.Diplomacy,
                PlayerSkillType.Survival,
                PlayerSkillType.Production
            ];

            foreach (PlayerSkillType skill in skillOrder)
            {
                int level = 0;

                if (getLevelFn != null && getLevelFn.IsValid)
                {
                    using var call = UFunctionCall.Create(statsComp, getLevelFn);
                    if (call.IsValid)
                    {
                        call.Set<byte>("SkillToUpdate", (byte)skill);
                        if (call.TryInvoke() && getLevelFn.TryGetPropertyOffset("ReturnValue", out _, out int retSize))
                        {
                            if (retSize == 1 && call.TryGetResult<byte>(out byte bVal, "ReturnValue"))
                            {
                                level = bVal;
                            }
                            else if (retSize == 4 && call.TryGetResult<int>(out int iVal, "ReturnValue"))
                            {
                                if (iVal > 120)
                                {
                                    float fVal = BitConverter.Int32BitsToSingle(iVal);
                                    if (float.IsFinite(fVal) && fVal > 0f && fVal <= 100f)
                                    {
                                        level = (int)MathF.Round(fVal);
                                    }
                                }
                                else
                                {
                                    level = iVal;
                                }
                            }
                        }
                    }
                }

                if (level <= 0)
                {
                    string skillProp = $"{skill}Skill";
                    if (ReadSkillProperty(statsComp, skillProp, out int propLevel) ||
                        ReadSkillProperty(actor, skillProp, out propLevel))
                    {
                        level = propLevel;
                    }
                }

                if (level > 0)
                {
                    result[skill.ToString()] = Math.Clamp(level, 1, 10);
                }
            }
        }
        catch
        {
            // Ignore reflection fallback issues on partial UE instances.
        }

        return result.Count > 0 ? result : null;
    }

    private static bool ReadSkillProperty(UObject target, string propName, out int level)
    {
        level = 0;
        if (target.TryGetProperty<float>(propName, out float fVal) && float.IsFinite(fVal) && fVal > 0f && fVal <= 100f)
        {
            level = (int)MathF.Round(fVal);
            return level > 0;
        }

        if (target.TryGetProperty<int>(propName, out int iVal) && iVal > 0 && iVal <= 100)
        {
            level = iVal;
            return true;
        }

        if (target.TryGetProperty<byte>(propName, out byte bVal) && bVal > 0 && bVal <= 100)
        {
            level = bVal;
            return true;
        }

        return false;
    }

    private static int? DecodeDefensiveAge(int rawAge, int? fallbackAge)
    {
        if (rawAge > 120)
        {
            float decoded = BitConverter.Int32BitsToSingle(rawAge);
            if (float.IsFinite(decoded) && decoded >= 1f && decoded <= 120f)
            {
                return (int)MathF.Round(decoded);
            }

            return fallbackAge;
        }

        return rawAge > 0 ? rawAge : fallbackAge;
    }

    public ActiveGameplayContext CaptureGameplayContext(
        NpcProfile npc,
        CampaignLedger ledger,
        double inGameDay,
        CerebrumConfig cfg,
        string? pendingHailTopic,
        NpcDossierStore? dossierStore = null,
        bool useEnvironmentCache = false,
        VillageConditionContext? cachedVillage = null,
        NearbyListenerContext? cachedListener = null,
        string? cachedNearbySummary = null)
    {
        var swTotal = Stopwatch.StartNew();

        var swStep = Stopwatch.StartNew();
        PlayerSensoryContext? playerCtx = CapturePlayerSensory();
        long playerMs = swStep.ElapsedMilliseconds;

        swStep.Restart();
        VillageConditionContext? villageCtx = useEnvironmentCache
            ? cachedVillage
            : CaptureVillageConditions(npc);
        long villageMs = swStep.ElapsedMilliseconds;

        swStep.Restart();
        (NearbyListenerContext? listenerCtx, string? nearbySummary) = useEnvironmentCache
            ? (cachedListener, cachedNearbySummary)
            : FindNearbyNpcsAndListener(npc, includeListener: cfg.EnableSocialAndProactiveEvents);
        long nearbyMs = swStep.ElapsedMilliseconds;

        swStep.Restart();
        string? possessionsSummary = CaptureNpcPossessionsSummary(npc, dossierStore);
        long possMs = swStep.ElapsedMilliseconds;

        swTotal.Stop();
        if (swTotal.ElapsedMilliseconds >= 50)
        {
            _logger.Info(
                $"[Cerebrum][Perf] CaptureGameplayContext: total={swTotal.ElapsedMilliseconds}ms " +
                $"(player={playerMs}ms, village={villageMs}ms, nearby={nearbyMs}ms, possessions={possMs}ms, cached={useEnvironmentCache}).");
        }

        string? favorSummary = null;
        if (ledger.GetActiveFavorForNpc(npc.NpcId) is { } favor)
        {
            favorSummary = $"Bring {favor.ItemDisplayName} x{favor.RequiredCount} by day {favor.DeadlineDay:0.#} (reward: {favor.RewardCoins} coins, +{favor.RewardReputation} rep)";
        }

        string? loanSummary = null;
        if (ledger.GetActiveLoanForNpc(npc.NpcId) is { } loan)
        {
            loanSummary = loan.IsOverdue
                ? $"OVERDUE debt of {loan.AmountDue} coins (due day {loan.DueDay:0.#})"
                : $"Active loan: {loan.AmountDue} coins due by day {loan.DueDay:0.#}";
        }

        string? incidentClue = null;
        if (ledger.GetActiveIncident() is { } incident)
        {
            if (string.Equals(incident.CulpritNpcId, npc.NpcId, StringComparison.OrdinalIgnoreCase))
            {
                incidentClue = $"Incident ({incident.Summary}) — YOU are secretly guilty and defensive.";
            }
            else if (incident.WitnessClues.TryGetValue(npc.NpcId, out string? witnessClue))
            {
                incidentClue = $"Incident ({incident.Summary}) — Witness observation: {witnessClue}";
            }
            else if (npc.IsPlayerVillager)
            {
                incidentClue = $"Village investigation active: {incident.Summary}";
            }
        }

        string? upbringingSummary = null;
        if (npc.IsChild)
        {
            HeirUpbringingRecord heir = ledger.GetHeirRecord();
            if (heir.Traits.Count > 0 || heir.SkillPoints.Count > 0)
            {
                string traits = string.Join(", ", heir.Traits);
                string skills = string.Join(", ", heir.SkillPoints.Select(k => $"{k.Key}:{k.Value:0}"));
                upbringingSummary = $"Traits=[{traits}] Skills=[{skills}]";
            }
        }

        (int carriedCount, float carriedKg) = ledger.GetCarriedSummary(npc.NpcId);

        string? activeVillageTaskSummary = null;
        string? villageTaskOpportunitySummary = null;
        try
        {
            IReadOnlyList<VillageTaskRecord> activeTasks = ledger.GetActiveVillageTasks();
            VillageTaskRecord? relevantTask = activeTasks.FirstOrDefault(
                t => string.Equals(t.GiverNpcId, npc.NpcId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(t.RecipientNpcId, npc.NpcId, StringComparison.OrdinalIgnoreCase));
            if (relevantTask is not null)
            {
                activeVillageTaskSummary =
                    $"Task '{relevantTask.TaskId}': deliver {relevantTask.ResourceName} x{relevantTask.RequiredCount} to {relevantTask.RecipientName} ({relevantTask.RecipientRole}) for {relevantTask.GiverName} by day {relevantTask.DeadlineDay:0.#} (NO gold reward; improves village mood & relations).";
            }
            else if (villageCtx is not null && !string.IsNullOrWhiteSpace(villageCtx.MissingSummary))
            {
                string? inferredResource = VillageTaskService.InferResourceFromDeficit(villageCtx.MissingSummary);
                if (!string.IsNullOrWhiteSpace(inferredResource))
                {
                    string recipientName = listenerCtx?.DisplayName ?? npc.DisplayName;
                    string recipientRole = listenerCtx?.Role ?? npc.RoleOrOccupation;
                    string recipientId = listenerCtx?.NpcId ?? npc.NpcId;
                    villageTaskOpportunitySummary =
                        $"Village deficit: {villageCtx.MissingSummary}. Suggested aid task (accept_village_task): deliver {inferredResource} to {recipientName} (id='{recipientId}', role='{recipientRole}'). No gold reward; raises relations & mood via rumor.";
                }
            }
        }
        catch
        {
            // Optional village task context.
        }

        return new ActiveGameplayContext(
            Player: playerCtx,
            Village: villageCtx,
            NearbyListener: listenerCtx,
            ActiveFavorSummary: favorSummary,
            ActiveLoanSummary: loanSummary,
            ActiveIncidentClue: incidentClue,
            UpbringingSummary: upbringingSummary,
            PendingHailTopic: pendingHailTopic,
            CarriedItemsCount: carriedCount,
            CarriedWeightKg: carriedKg,
            NpcPossessionsSummary: possessionsSummary,
            NearbyNpcsSummary: nearbySummary,
            ActiveVillageTaskSummary: activeVillageTaskSummary,
            VillageTaskOpportunitySummary: villageTaskOpportunitySummary);
    }

    private string? CaptureNpcPossessionsSummary(NpcProfile npc, NpcDossierStore? dossierStore)
    {
        try
        {
            if (npc.ActorPtr != 0 &&
                NpcInventory is not null &&
                NpcInventory.HasInventoryComponent(npc.ActorPtr))
            {
                int coins = NpcInventory.GetNpcCoins(npc.ActorPtr);
                IReadOnlyList<InventoryStack> items = NpcInventory.GetNpcItems(npc.ActorPtr);
                string itemsText = items.Count == 0
                    ? "none"
                    : string.Join(", ", items.Take(10).Select(i => $"{i.DisplayName} x{i.Count}"));
                return $"Coins: {coins} | Items: {itemsText}";
            }

            return dossierStore?.GetPossessionsSummary(npc);
        }
        catch
        {
            return null;
        }
    }

    private PlayerSensoryContext? CapturePlayerSensory()
    {
        if (Player is null)
        {
            return null;
        }

        try
        {
            PlayerStateSnapshot? snap = Player.GetSnapshot();
            if (snap is null)
            {
                return null;
            }

            PlayerWeightAndCoins? carryAndCoins = Inventory?.GetPlayerCarryWeightAndCoins();
            float currentWeight = carryAndCoins?.CurrentWeightKg ?? snap.CurrentWeightKg;
            float maxWeight = carryAndCoins?.MaxWeightKg ?? snap.MaxWeightKg;
            int coins = carryAndCoins?.Coins ?? snap.Coins;

            IReadOnlyList<InventoryStack> equippedStacks = Inventory?.GetPlayerEquippedItems() ?? Array.Empty<InventoryStack>();
            string[] equippedItems = equippedStacks
                .Where(s => !string.IsNullOrWhiteSpace(s.DisplayName))
                .Select(s => s.Count > 1 ? $"{s.DisplayName} x{s.Count}" : s.DisplayName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            float maxHp = Math.Max(1f, snap.MaxHealth);
            float maxStam = Math.Max(1f, snap.MaxStamina);

            return new PlayerSensoryContext(
                HealthNormalized: Math.Clamp(snap.Health / maxHp, 0f, 1f),
                StaminaNormalized: Math.Clamp(snap.Stamina / maxStam, 0f, 1f),
                FoodNormalized: Math.Clamp(snap.Food > 1.05f ? snap.Food / 100f : snap.Food, 0f, 1f),
                WaterNormalized: Math.Clamp(snap.Water > 1.05f ? snap.Water / 100f : snap.Water, 0f, 1f),
                DirtinessNormalized: 0f,
                Temperature: snap.Temperature,
                Coins: coins,
                CurrentWeightKg: currentWeight,
                MaxWeightKg: maxWeight,
                IsInCombat: snap.IsInCombat,
                IsMounted: snap.IsMounted,
                TopItems: Array.Empty<InventoryItemSummary>(),
                EquippedItems: equippedItems);
        }
        catch
        {
            return null;
        }
    }

    private VillageConditionContext? CaptureVillageConditions(NpcProfile npc)
    {
        if (Village is null)
        {
            return null;
        }

        try
        {
            VillageOverviewSnapshot overview = Village.GetPlayerVillageOverview();
            if (string.IsNullOrWhiteSpace(overview.VillageName) && overview.BuildingCount == 0 && overview.PopulationCount == 0)
            {
                return null;
            }

            var alerts = new List<string>();
            if (overview.TaxDebtCoins > 0)
            {
                alerts.Add($"Unpaid tax debt: {overview.TaxDebtCoins} coins");
            }

            foreach (VillageBuildingInfo b in overview.Buildings)
            {
                if (b.ConditionPercent < 50f)
                {
                    alerts.Add($"{b.Name} needs repairs ({b.ConditionPercent:0}%)");
                }
            }

            bool hasRealVillageName =
                !string.IsNullOrWhiteSpace(overview.VillageName) &&
                !string.Equals(overview.VillageName.Trim(), "Player Village", StringComparison.OrdinalIgnoreCase);
            bool matchesVillageName =
                hasRealVillageName &&
                !string.IsNullOrWhiteSpace(npc.Settlement) &&
                string.Equals(overview.VillageName.Trim(), npc.Settlement.Trim(), StringComparison.OrdinalIgnoreCase);
            bool effectiveIsPlayerVillager = npc.IsPlayerVillager || matchesVillageName;

            string? missingSummary = overview.MissingSummary is { Count: > 0 }
                ? string.Join("; ", overview.MissingSummary.Take(8))
                : null;

            _logger.Info(
                $"[Cerebrum][Village] Village snapshot: name='{overview.VillageName}', pop={overview.PopulationCount}, " +
                $"buildings={overview.BuildingCount}/{overview.MaxBuildings}, workers={overview.TotalWorkers}/{overview.MaxWorkers}, " +
                $"food={overview.FoodStock:0.#}/{overview.FoodDemandPerDay:0.#}, water={overview.WaterStock:0.#}/{overview.WaterDemandPerDay:0.#}, " +
                $"wood={overview.WoodStock:0.#}/{overview.WoodDemandPerDay:0.#}, tax={overview.TaxOwedCoins}, debt={overview.TaxDebtCoins}, " +
                $"stage='{overview.DevelopmentStage}', isPlayerVillager={effectiveIsPlayerVillager}, alerts={alerts.Count}, missing='{missingSummary ?? "none"}'.");

            return new VillageConditionContext(
                VillageName: overview.VillageName,
                PopulationCount: overview.PopulationCount,
                DynastyReputation: (int)MathF.Round(overview.DynastyReputation),
                TaxOwedCoins: overview.TaxOwedCoins,
                IsPlayerVillager: effectiveIsPlayerVillager,
                Alerts: alerts.Take(4).ToArray(),
                FoodStock: overview.FoodStock,
                FoodDemandPerDay: overview.FoodDemandPerDay,
                WaterStock: overview.WaterStock,
                WaterDemandPerDay: overview.WaterDemandPerDay,
                WoodStock: overview.WoodStock,
                WoodDemandPerDay: overview.WoodDemandPerDay,
                TotalWorkers: overview.TotalWorkers,
                MaxWorkers: overview.MaxWorkers,
                BuildingCount: overview.BuildingCount,
                MaxBuildings: overview.MaxBuildings,
                DevelopmentStage: overview.DevelopmentStage,
                MissingSummary: missingSummary,
                TaxDebtCoins: overview.TaxDebtCoins);
        }
        catch
        {
            return null;
        }
    }

    private (NearbyListenerContext? Listener, string? NearbySummary) FindNearbyNpcsAndListener(
        NpcProfile primarySpeaker,
        bool includeListener)
    {
        if (Npc is null)
        {
            return (null, null);
        }

        try
        {
            IReadOnlyList<NpcSnapshot> nearby = Npc.FindNearbyNpcs(radiusMeters: 8.0f);
            GameVector3? speakerLocation = primarySpeaker.ActorPtr != 0
                ? Npc.GetActorLocation(primarySpeaker.ActorPtr)
                : null;

            NearbyListenerContext? listener = null;
            var summaryEntries = new List<string>(6);

            foreach (NpcSnapshot candidate in nearby)
            {
                if (candidate.ActorPtr == 0 ||
                    candidate.ActorPtr == primarySpeaker.ActorPtr ||
                    IsRawUeActorName(candidate.DisplayName))
                {
                    continue;
                }

                string candidateId = NpcDossierStore.BuildReadableNpcId(candidate.PersistentNpcId, candidate.DisplayName);
                if (string.Equals(candidateId, primarySpeaker.NpcId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(candidate.DisplayName, primarySpeaker.DisplayName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string role = string.IsNullOrWhiteSpace(candidate.Role) ? "Villager" : candidate.Role.Trim();
                if (summaryEntries.Count < 6)
                {
                    summaryEntries.Add($"{candidate.DisplayName} ({role})");
                }

                if (includeListener && listener is null)
                {
                    float distanceMeters = speakerLocation.HasValue
                        ? candidate.Location.DistanceMetersTo(speakerLocation.Value)
                        : 0f;
                    if (!speakerLocation.HasValue || distanceMeters <= 4.5f)
                    {
                        listener = new NearbyListenerContext(
                            candidateId,
                            candidate.DisplayName,
                            role,
                            candidate.ActorPtr);
                    }
                }
            }

            string? summary = summaryEntries.Count > 0 ? string.Join(", ", summaryEntries) : null;
            return (listener, summary);
        }
        catch
        {
            // Ignore live world query issues when outside active map.
            return (null, null);
        }
    }

    public static bool IsRawUeActorName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        string trimmed = name.Trim();
        return trimmed.StartsWith("BP_", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("Default__", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("SK_", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("_C_", StringComparison.OrdinalIgnoreCase);
    }
}
