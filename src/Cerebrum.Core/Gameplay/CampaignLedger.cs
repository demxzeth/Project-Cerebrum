using Cerebrum.Core.Contracts;
using Cerebrum.Core.Memory;

namespace Cerebrum.Core.Gameplay;

public sealed record DailyGiftRecord(
    string NpcId,
    int InGameDayInt,
    int CoinsGiven,
    int ItemsGiven);

public sealed record BargainRecord(
    string NpcId,
    float BuyMultiplier,
    float SellMultiplier,
    double ExpiresDay);

public sealed record CarriedItemStack(
    string RowName,
    string DisplayName,
    int Count,
    float UnitWeightKg);

public sealed record FavorQuestRecord(
    string QuestId,
    string GiverNpcId,
    string GiverName,
    string ItemRowName,
    string ItemDisplayName,
    int RequiredCount,
    int RewardCoins,
    int RewardReputation,
    double CreatedDay,
    double DeadlineDay,
    bool Completed);

public sealed record LoanRecord(
    string LoanId,
    string CreditorNpcId,
    string CreditorName,
    int Principal,
    int AmountDue,
    double DueDay,
    bool IsOverdue,
    bool Repaid);

public sealed record VillageIncidentRecord(
    string IncidentId,
    int Year,
    string Season,
    string Summary,
    string CulpritNpcId,
    string CulpritName,
    Dictionary<string, string> WitnessClues,
    bool Resolved);

public sealed record HeirUpbringingRecord(
    double LastLessonDay,
    Dictionary<string, float> SkillPoints,
    List<string> Traits);

public sealed record NpcInteractionMeta(
    double LastSpokenDay,
    double LastHailDay,
    string? PendingHailTopic);

public sealed class CampaignLedgerData
{
    public Dictionary<string, DailyGiftRecord> DailyGifts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, BargainRecord> Bargains { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<CarriedItemStack>> CarriedItems { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<FavorQuestRecord> Favors { get; set; } = new();
    public List<VillageTaskRecord> ActiveVillageTasks { get; set; } = new();
    public List<LoanRecord> Loans { get; set; } = new();
    public List<VillageIncidentRecord> Incidents { get; set; } = new();
    public HeirUpbringingRecord Heir { get; set; } = new(-999.0, new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase), new List<string>());
    public Dictionary<string, NpcInteractionMeta> NpcMeta { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Thread-safe, atomic JSON ledger storing save-scoped gameplay state in &lt;saveDir&gt;/ledger.json.
/// </summary>
public sealed class CampaignLedger
{
    public const string LedgerFileName = "ledger.json";
    public const float MaxCompanionCarryWeightKg = 45.0f;

    private readonly object _configLock = new();
    private string? _saveDirectory;
    private CampaignLedgerData _inMemoryFallback = new();

    public CampaignLedger(string? saveDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(saveDirectory))
        {
            SetSaveDirectory(saveDirectory);
        }
    }

    public bool IsInitialized
    {
        get
        {
            lock (_configLock)
            {
                return !string.IsNullOrWhiteSpace(_saveDirectory);
            }
        }
    }

    public void SetSaveDirectory(string saveDirectory)
    {
        if (string.IsNullOrWhiteSpace(saveDirectory))
        {
            throw new ArgumentException("Save directory cannot be null or whitespace.", nameof(saveDirectory));
        }

        string fullPath = Path.GetFullPath(saveDirectory);
        Directory.CreateDirectory(fullPath);

        lock (_configLock)
        {
            _saveDirectory = fullPath;
        }
    }

    public void ResetInMemory()
    {
        lock (_configLock)
        {
            _inMemoryFallback = new CampaignLedgerData();
        }
    }

    public bool TryConsumeDailyAllowance(string npcId, string? role, int dayInt, int coinsDelta, int itemsDelta)
    {
        if (JsonFileStorage.IsEphemeralNpc(npcId) || (coinsDelta <= 0 && itemsDelta <= 0))
        {
            return false;
        }

        (int maxCoins, int maxItems) = ResolveAllowanceCaps(role);
        return Mutate(data =>
        {
            string key = npcId.Trim();
            data.DailyGifts.TryGetValue(key, out DailyGiftRecord? existing);
            int curCoins = existing is not null && existing.InGameDayInt == dayInt ? existing.CoinsGiven : 0;
            int curItems = existing is not null && existing.InGameDayInt == dayInt ? existing.ItemsGiven : 0;

            if (curCoins + coinsDelta > maxCoins || curItems + itemsDelta > maxItems)
            {
                return false;
            }

            data.DailyGifts[key] = new DailyGiftRecord(key, dayInt, curCoins + coinsDelta, curItems + itemsDelta);
            return true;
        });
    }

    public void SetBargain(string npcId, float buyMultiplier, float sellMultiplier, double expiresDay)
    {
        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return;
        }

        Mutate(data =>
        {
            data.Bargains[npcId.Trim()] = new BargainRecord(
                npcId.Trim(),
                Math.Clamp(buyMultiplier, 0.70f, 1.40f),
                Math.Clamp(sellMultiplier, 0.75f, 1.30f),
                expiresDay);
            return true;
        }, persist: true);
    }

    public BargainRecord? GetActiveBargain(string npcId, double currentDay)
    {
        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return null;
        }

        return Read(data =>
        {
            if (data.Bargains.TryGetValue(npcId.Trim(), out BargainRecord? rec) && rec.ExpiresDay >= currentDay)
            {
                return rec;
            }

            return null;
        });
    }

    public bool AddCarriedItem(string npcId, string rowName, string displayName, int count, float unitWeightKg, out float resultingWeightKg)
    {
        float weightResult = 0f;
        bool ok = Mutate(data =>
        {
            string key = npcId.Trim();
            if (!data.CarriedItems.TryGetValue(key, out List<CarriedItemStack>? list))
            {
                list = new List<CarriedItemStack>();
                data.CarriedItems[key] = list;
            }

            float currentWeight = list.Sum(s => s.Count * Math.Max(0.01f, s.UnitWeightKg));
            float addedWeight = count * Math.Max(0.01f, unitWeightKg);
            if (currentWeight + addedWeight > MaxCompanionCarryWeightKg)
            {
                weightResult = currentWeight;
                return false;
            }

            int idx = list.FindIndex(s => string.Equals(s.RowName, rowName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                CarriedItemStack cur = list[idx];
                list[idx] = cur with { Count = cur.Count + count };
            }
            else
            {
                list.Add(new CarriedItemStack(rowName, displayName, count, unitWeightKg));
            }

            weightResult = currentWeight + addedWeight;
            return true;
        });

        resultingWeightKg = weightResult;
        return ok;
    }

    public IReadOnlyList<CarriedItemStack> TakeAllCarriedItems(string npcId)
    {
        if (string.IsNullOrWhiteSpace(npcId))
        {
            return Array.Empty<CarriedItemStack>();
        }

        IReadOnlyList<CarriedItemStack> taken = Array.Empty<CarriedItemStack>();
        Mutate(data =>
        {
            string key = npcId.Trim();
            if (data.CarriedItems.TryGetValue(key, out List<CarriedItemStack>? list) && list.Count > 0)
            {
                taken = list.ToArray();
                list.Clear();
                return true;
            }

            return false;
        });

        return taken;
    }

    public (int StackCount, float TotalWeightKg) GetCarriedSummary(string npcId)
    {
        if (string.IsNullOrWhiteSpace(npcId))
        {
            return (0, 0f);
        }

        return Read(data =>
        {
            if (!data.CarriedItems.TryGetValue(npcId.Trim(), out List<CarriedItemStack>? list) || list.Count == 0)
            {
                return (0, 0f);
            }

            int count = list.Sum(s => s.Count);
            float kg = list.Sum(s => s.Count * Math.Max(0.01f, s.UnitWeightKg));
            return (count, kg);
        });
    }

    public void UpsertFavor(FavorQuestRecord favor)
    {
        ArgumentNullException.ThrowIfNull(favor);
        Mutate(data =>
        {
            data.Favors.RemoveAll(f => !f.Completed && string.Equals(f.GiverNpcId, favor.GiverNpcId, StringComparison.OrdinalIgnoreCase));
            data.Favors.Add(favor);
            return true;
        });
    }

    public FavorQuestRecord? GetActiveFavorForNpc(string npcId)
    {
        if (string.IsNullOrWhiteSpace(npcId))
        {
            return null;
        }

        return Read(data => data.Favors.FirstOrDefault(
            f => !f.Completed && string.Equals(f.GiverNpcId, npcId.Trim(), StringComparison.OrdinalIgnoreCase)));
    }

    public FavorQuestRecord? CompleteFavor(string npcId)
    {
        if (string.IsNullOrWhiteSpace(npcId))
        {
            return null;
        }

        FavorQuestRecord? completed = null;
        Mutate(data =>
        {
            int idx = data.Favors.FindIndex(
                f => !f.Completed && string.Equals(f.GiverNpcId, npcId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return false;
            }

            completed = data.Favors[idx] with { Completed = true };
            data.Favors[idx] = completed;
            return true;
        });

        return completed;
    }

    public void AddLoan(LoanRecord loan)
    {
        ArgumentNullException.ThrowIfNull(loan);
        Mutate(data =>
        {
            data.Loans.Add(loan);
            return true;
        });
    }

    public LoanRecord? GetActiveLoanForNpc(string npcId)
    {
        if (string.IsNullOrWhiteSpace(npcId))
        {
            return null;
        }

        return Read(data => data.Loans.FirstOrDefault(
            l => !l.Repaid && string.Equals(l.CreditorNpcId, npcId.Trim(), StringComparison.OrdinalIgnoreCase)));
    }

    public bool HasAnyOverdueLoan() =>
        Read(data => data.Loans.Any(l => !l.Repaid && l.IsOverdue));

    public IReadOnlyList<LoanRecord> MarkOverdueLoans(double currentDay)
    {
        var newlyOverdue = new List<LoanRecord>();
        Mutate(data =>
        {
            bool changed = false;
            for (int i = 0; i < data.Loans.Count; i++)
            {
                LoanRecord l = data.Loans[i];
                if (!l.Repaid && !l.IsOverdue && currentDay > l.DueDay)
                {
                    LoanRecord updated = l with { IsOverdue = true };
                    data.Loans[i] = updated;
                    newlyOverdue.Add(updated);
                    changed = true;
                }
            }

            return changed;
        });

        return newlyOverdue;
    }

    public LoanRecord? RepayLoan(string npcId)
    {
        if (string.IsNullOrWhiteSpace(npcId))
        {
            return null;
        }

        LoanRecord? repaid = null;
        Mutate(data =>
        {
            int idx = data.Loans.FindIndex(
                l => !l.Repaid && string.Equals(l.CreditorNpcId, npcId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return false;
            }

            repaid = data.Loans[idx] with { Repaid = true, IsOverdue = false };
            data.Loans[idx] = repaid;
            return true;
        });

        return repaid;
    }

    public VillageIncidentRecord? GetActiveIncident() =>
        Read(data => data.Incidents.FirstOrDefault(i => !i.Resolved));

    public VillageIncidentRecord? GetOrCreateSeasonalIncident(int year, string season, Func<VillageIncidentRecord> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        VillageIncidentRecord? result = null;

        Mutate(data =>
        {
            VillageIncidentRecord? existing = data.Incidents.FirstOrDefault(
                i => i.Year == year && string.Equals(i.Season, season, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                result = existing;
                return false;
            }

            VillageIncidentRecord created = factory();
            data.Incidents.Add(created);
            result = created;
            return true;
        });

        return result;
    }

    public VillageIncidentRecord? ResolveIncident(string? incidentId = null)
    {
        VillageIncidentRecord? resolved = null;
        Mutate(data =>
        {
            int idx = string.IsNullOrWhiteSpace(incidentId)
                ? data.Incidents.FindIndex(i => !i.Resolved)
                : data.Incidents.FindIndex(i => !i.Resolved && string.Equals(i.IncidentId, incidentId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return false;
            }

            resolved = data.Incidents[idx] with { Resolved = true };
            data.Incidents[idx] = resolved;
            return true;
        });

        return resolved;
    }

    public bool RecordHeirLesson(string skillName, string trait, double currentDay, float xpAmount, out HeirUpbringingRecord updated)
    {
        HeirUpbringingRecord? snapshot = null;
        bool recorded = Mutate(data =>
        {
            if ((int)Math.Floor(currentDay) <= (int)Math.Floor(data.Heir.LastLessonDay))
            {
                snapshot = data.Heir;
                return false;
            }

            var skills = new Dictionary<string, float>(data.Heir.SkillPoints, StringComparer.OrdinalIgnoreCase);
            skills.TryGetValue(skillName, out float cur);
            skills[skillName] = cur + xpAmount;

            var traits = new List<string>(data.Heir.Traits);
            if (!string.IsNullOrWhiteSpace(trait))
            {
                string trimmedTrait = trait.Trim();
                if (!traits.Contains(trimmedTrait, StringComparer.OrdinalIgnoreCase))
                {
                    traits.Add(trimmedTrait);
                    if (traits.Count > 6)
                    {
                        traits.RemoveAt(0);
                    }
                }
            }

            data.Heir = new HeirUpbringingRecord(currentDay, skills, traits);
            snapshot = data.Heir;
            return true;
        });

        updated = snapshot ?? new HeirUpbringingRecord(currentDay, new(), new());
        return recorded;
    }

    public HeirUpbringingRecord GetHeirRecord() =>
        Read(data => data.Heir);

    public NpcInteractionMeta GetNpcMeta(string npcId)
    {
        if (string.IsNullOrWhiteSpace(npcId))
        {
            return new NpcInteractionMeta(-1, -1, null);
        }

        return Read(data => data.NpcMeta.TryGetValue(npcId.Trim(), out NpcInteractionMeta? meta)
            ? meta
            : new NpcInteractionMeta(-1, -1, null));
    }

    public void RecordSpokenDay(string npcId, double inGameDay)
    {
        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return;
        }

        Mutate(data =>
        {
            string key = npcId.Trim();
            data.NpcMeta.TryGetValue(key, out NpcInteractionMeta? meta);
            data.NpcMeta[key] = new NpcInteractionMeta(
                inGameDay,
                meta?.LastHailDay ?? -1,
                meta?.PendingHailTopic);
            return true;
        });
    }

    public void RecordHail(string npcId, double inGameDay, string topic)
    {
        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return;
        }

        Mutate(data =>
        {
            string key = npcId.Trim();
            data.NpcMeta.TryGetValue(key, out NpcInteractionMeta? meta);
            data.NpcMeta[key] = new NpcInteractionMeta(
                meta?.LastSpokenDay ?? -1,
                inGameDay,
                topic);
            return true;
        });
    }

    public string? ConsumePendingHail(string npcId)
    {
        if (JsonFileStorage.IsEphemeralNpc(npcId))
        {
            return null;
        }

        string? topic = null;
        Mutate(data =>
        {
            string key = npcId.Trim();
            if (!data.NpcMeta.TryGetValue(key, out NpcInteractionMeta? meta) ||
                string.IsNullOrWhiteSpace(meta.PendingHailTopic))
            {
                return false;
            }

            topic = meta.PendingHailTopic;
            data.NpcMeta[key] = meta with { PendingHailTopic = null };
            return true;
        });

        return topic;
    }

    public bool HasAnyPotentialHailCandidate(double currentDay)
    {
        int dayInt = (int)Math.Floor(currentDay);
        return Read(data =>
            data.Loans.Any(l => !l.Repaid && l.IsOverdue) ||
            data.Favors.Any(f => !f.Completed && (f.DeadlineDay - currentDay) <= 0.5) ||
            data.NpcMeta.Values.Any(m =>
                m.LastSpokenDay > 0 &&
                (currentDay - m.LastSpokenDay) >= 5.0 &&
                (int)Math.Floor(m.LastHailDay) < dayInt));
    }

    private static (int MaxCoins, int MaxItems) ResolveAllowanceCaps(string? role)
    {
        string r = role?.ToLowerInvariant() ?? string.Empty;
        if (r.Contains("merchant") || r.Contains("vendor") || r.Contains("trader") ||
            r.Contains("elder") || r.Contains("castellan") || r.Contains("smith") ||
            r.Contains("торгов") || r.Contains("кузнец") || r.Contains("старост"))
        {
            return (120, 4);
        }

        return (25, 2);
    }

    private string? GetLedgerPath()
    {
        lock (_configLock)
        {
            return string.IsNullOrWhiteSpace(_saveDirectory)
                ? null
                : Path.Combine(_saveDirectory, LedgerFileName);
        }
    }

    private T Read<T>(Func<CampaignLedgerData, T> selector)
    {
        string? path = GetLedgerPath();
        if (path is null)
        {
            lock (_configLock)
            {
                Normalize(_inMemoryFallback);
                return selector(_inMemoryFallback);
            }
        }

        object fileLock = JsonFileStorage.GetLockForPath(path);
        lock (fileLock)
        {
            CampaignLedgerData data = JsonFileStorage.ReadOrDefault<CampaignLedgerData>(path) ?? new CampaignLedgerData();
            Normalize(data);
            return selector(data);
        }
    }

    private bool Mutate(Func<CampaignLedgerData, bool> mutator, bool persist = true)
    {
        string? path = GetLedgerPath();
        if (path is null)
        {
            lock (_configLock)
            {
                Normalize(_inMemoryFallback);
                return mutator(_inMemoryFallback);
            }
        }

        object fileLock = JsonFileStorage.GetLockForPath(path);
        lock (fileLock)
        {
            CampaignLedgerData data = JsonFileStorage.ReadOrDefault<CampaignLedgerData>(path) ?? new CampaignLedgerData();
            Normalize(data);
            bool modified = mutator(data);
            if (modified && persist)
            {
                JsonFileStorage.WriteAtomic(path, data);
            }

            return modified;
        }
    }

    public IReadOnlyList<VillageTaskRecord> GetActiveVillageTasks(
        string? giverNpcId = null,
        string? recipientNpcId = null) =>
        Read(data =>
            data.ActiveVillageTasks
                .Where(t => !t.Completed)
                .Where(t => string.IsNullOrWhiteSpace(giverNpcId) ||
                            string.Equals(t.GiverNpcId, giverNpcId.Trim(), StringComparison.OrdinalIgnoreCase))
                .Where(t => string.IsNullOrWhiteSpace(recipientNpcId) ||
                            string.Equals(t.RecipientNpcId, recipientNpcId.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList());

    public VillageTaskRecord? GetVillageTaskById(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        string needle = taskId.Trim();
        return Read(data => data.ActiveVillageTasks.FirstOrDefault(
            t => string.Equals(t.TaskId, needle, StringComparison.OrdinalIgnoreCase)));
    }

    public bool TryAddVillageTask(VillageTaskRecord task)
    {
        if (task is null || string.IsNullOrWhiteSpace(task.TaskId))
        {
            return false;
        }

        return Mutate(data =>
        {
            bool exists = data.ActiveVillageTasks.Any(
                t => string.Equals(t.TaskId, task.TaskId, StringComparison.OrdinalIgnoreCase));
            if (exists)
            {
                return false;
            }

            data.ActiveVillageTasks.Add(task);
            return true;
        });
    }

    public bool MarkVillageTaskCompleted(string taskId, long rumorId, out VillageTaskRecord? completedTask)
    {
        VillageTaskRecord? result = null;
        bool updated = Mutate(data =>
        {
            int idx = data.ActiveVillageTasks.FindIndex(
                t => string.Equals(t.TaskId, taskId, StringComparison.OrdinalIgnoreCase) && !t.Completed);
            if (idx < 0)
            {
                return false;
            }

            result = data.ActiveVillageTasks[idx] with
            {
                Completed = true,
                RumorId = rumorId > 0 ? rumorId : data.ActiveVillageTasks[idx].RumorId
            };
            data.ActiveVillageTasks[idx] = result;
            return true;
        });

        completedTask = result;
        return updated;
    }

    private static void Normalize(CampaignLedgerData data)
    {
        data.DailyGifts ??= new(StringComparer.OrdinalIgnoreCase);
        data.Bargains ??= new(StringComparer.OrdinalIgnoreCase);
        data.CarriedItems ??= new(StringComparer.OrdinalIgnoreCase);
        data.Favors ??= new();
        data.ActiveVillageTasks ??= new();
        data.Loans ??= new();
        data.Incidents ??= new();
        data.Heir ??= new(-999.0, new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase), new List<string>());
        data.NpcMeta ??= new(StringComparer.OrdinalIgnoreCase);
    }
}
