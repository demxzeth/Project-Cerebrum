using System.Globalization;
using System.Text.RegularExpressions;
using Cerebrum.Core.Contracts;
using Longhouse.Core;
using Longhouse.UE5;

namespace Cerebrum.Mod;

/// <summary>
/// Safely extracts NPC identity and dialogue state from UE 4.27 <c>UI_Dialogue_C</c> objects
/// using FProperty reads, live UMG TextBlock reads (<c>GetWidgetText</c>), and one-time class metadata dumps.
/// Never throws on missing properties or null pointers; always falls back to sensible defaults.
/// </summary>
public sealed partial class NpcContextExtractor
{
    private const string DefaultNpcId = "npc_unknown";
    private const string DefaultDisplayName = "Villager";
    private const string DefaultRole = "Villager";
    private const string DefaultSettlement = "Valley";
    private const int DefaultAffection = 0;
    private const int DefaultMood = 50;
    private const int MetadataDumpPreviewChars = 2000;

    private static readonly string[] NpcReferencePropertyCandidates =
        ["NPCReference", "InDialogue", "DialogueNPC", "NPC"];

    private static readonly string[] RolePropertyCandidates =
        ["Profession", "Occupation", "Job", "WorkplaceName", "NPCJob", "Role"];

    private static readonly string[] SettlementPropertyCandidates =
        ["Settlement", "VillageName", "HomeVillage", "SettlementName", "Village"];

    private static readonly string[] GenderPropertyCandidates =
        ["Gender", "Sex"];

    private static readonly string[] FamilyRelationPropertyCandidates =
        ["FamilyRelation", "Relation", "Relationship", "FamilyRole"];

    private bool _dumpedDialogueMetadata;
    private bool _dumpedNpcMetadata;

    public NpcProfile ExtractFromDialogue(nint dialoguePtr, ILogger? logger = null)
    {
        if (dialoguePtr == 0)
        {
            return new NpcProfile(DefaultNpcId, DefaultDisplayName, DefaultRole, DefaultSettlement, DefaultAffection, DefaultMood);
        }

        return ExtractFromDialogue(new UObject(dialoguePtr), logger);
    }

    public NpcProfile ExtractFromDialogue(UObject? dialogue, ILogger? logger = null)
    {
        if (dialogue == null || !dialogue.IsValid)
        {
            return new NpcProfile(DefaultNpcId, DefaultDisplayName, DefaultRole, DefaultSettlement, DefaultAffection, DefaultMood);
        }

        string npcId = DefaultNpcId;
        string displayName = DefaultDisplayName;
        string roleOrOccupation = DefaultRole;
        string settlement = DefaultSettlement;
        int affection = DefaultAffection;
        int mood = DefaultMood;
        int? age = null;
        string? gender = null;
        string? familyRelation = null;
        string? personalityHint = null;

        string? speakerNameText = null;
        string? ageText = null;
        string? affectionText = null;
        string? moodText = null;

        try
        {
            DumpClassMetadataOnce(dialogue.GetClass(), ref _dumpedDialogueMetadata, "UI_Dialogue_C", logger);

            UObject? npcObj = TryGetFirstObjectPropertySafe(dialogue, NpcReferencePropertyCandidates, out string? matchedNpcProp, logger);
            if (npcObj != null && npcObj.IsValid)
            {
                DumpClassMetadataOnce(npcObj.GetClass(), ref _dumpedNpcMetadata, matchedNpcProp ?? "NPCReference", logger);

                string? npcClassName = npcObj.GetClass()?.GetName();
                bool isDialogueAsset = string.Equals(npcClassName, "Dialogue", StringComparison.OrdinalIgnoreCase);

                string rawName = npcObj.GetName();
                if (!isDialogueAsset && !string.IsNullOrWhiteSpace(rawName))
                {
                    npcId = rawName.Trim();
                    displayName = FormatDisplayName(npcId);
                }

                roleOrOccupation = TryReadFirstStringOrObjectName(npcObj, RolePropertyCandidates, logger) ?? DefaultRole;
                settlement = TryReadFirstStringOrObjectName(npcObj, SettlementPropertyCandidates, logger) ?? DefaultSettlement;
                gender = TryExtractGender(npcObj, logger);
                familyRelation = TryReadFirstStringOrObjectName(npcObj, FamilyRelationPropertyCandidates, logger);
            }

            // Priority DisplayName from live UI widget SpeakerName (e.g. "Alwin").
            speakerNameText = TryGetChildWidgetTextSafe(dialogue, "SpeakerName", logger);
            if (!string.IsNullOrWhiteSpace(speakerNameText))
            {
                displayName = speakerNameText;
                if (npcId == DefaultNpcId)
                {
                    npcId = BuildFallbackNpcIdFromName(speakerNameText);
                }
            }

            // Optional UI widget fallbacks for role and family relation.
            if (roleOrOccupation == DefaultRole)
            {
                string? roleWidgetText =
                    TryGetChildWidgetTextSafe(dialogue, "txt_Profession", logger) ??
                    TryGetChildWidgetTextSafe(dialogue, "txt_Job", logger);
                if (!string.IsNullOrWhiteSpace(roleWidgetText))
                {
                    roleOrOccupation = roleWidgetText;
                }
            }

            if (string.IsNullOrWhiteSpace(familyRelation))
            {
                familyRelation = TryGetChildWidgetTextSafe(dialogue, "txt_Relation", logger);
            }

            // Personality archetypes are omitted: ordinary villagers rely on role, affection, mood, and skills.
            ageText = TryGetChildWidgetTextSafe(dialogue, "txt_Age", logger);
            if (TryParseUnsignedInt(ageText, out int parsedAge))
            {
                age = parsedAge;
            }

            personalityHint = null;

            // Affection: TryGetProperty<int> first, then txt_Affection widget fallback.
            bool hasAffection =
                TryGetIntPropertySafe(dialogue, "Affection", out affection, logger) ||
                (npcObj != null && TryGetIntPropertySafe(npcObj, "Affection", out affection, logger));

            if (!hasAffection)
            {
                affectionText = TryGetChildWidgetTextSafe(dialogue, "txt_Affection", logger);
                affection = TryParseLeadingInt(affectionText, out int parsedAffection)
                    ? parsedAffection
                    : DefaultAffection;
            }

            // Mood: TryGetProperty<int> first, then txt_Mood widget fallback.
            bool hasMood =
                TryGetIntPropertySafe(dialogue, "Mood", out mood, logger) ||
                (npcObj != null && TryGetIntPropertySafe(npcObj, "Mood", out mood, logger));

            if (!hasMood)
            {
                moodText = TryGetChildWidgetTextSafe(dialogue, "txt_Mood", logger);
                mood = TryParseLeadingInt(moodText, out int parsedMood)
                    ? parsedMood
                    : DefaultMood;
            }

            logger?.Info(
                $"[Cerebrum] NpcContextExtractor: npcId='{npcId}', displayName='{displayName}', " +
                $"age={age?.ToString() ?? "<null>"}, gender='{gender ?? "<null>"}', " +
                $"role='{roleOrOccupation}', settlement='{settlement}', family='{familyRelation ?? "<null>"}', " +
                $"affection={affection}, mood={mood}, personalityHint='{personalityHint ?? "<null>"}'.");

            // TODO: полная интеграция LLM в геймплей (изменение affection, настроения, подарки, динамические квесты)
        }
        catch (Exception ex)
        {
            logger?.Warn($"[Cerebrum] NpcContextExtractor fallback due to error: {ex.Message}");
        }

        return new NpcProfile(
            NpcId: npcId,
            DisplayName: displayName,
            RoleOrOccupation: roleOrOccupation,
            Settlement: settlement,
            Affection: affection,
            Mood: mood,
            PersonalityHint: personalityHint,
            Age: age,
            Gender: gender,
            FamilyRelation: familyRelation);
    }

    private static void DumpClassMetadataOnce(UClass? cls, ref bool dumpedFlag, string label, ILogger? logger)
    {
        if (dumpedFlag || cls == null || !cls.IsValid)
        {
            return;
        }

        dumpedFlag = true;
        try
        {
            string? json = cls.ExportMetadataJson();
            if (string.IsNullOrWhiteSpace(json))
            {
                logger?.Info($"[Cerebrum] ExportMetadataJson for {label} ({cls.GetName()}) returned empty.");
                return;
            }

            string preview = json.Length > MetadataDumpPreviewChars
                ? json[..MetadataDumpPreviewChars] + $"... (total {json.Length} chars)"
                : json;
            logger?.Info($"[Cerebrum] Metadata dump [{label} / {cls.GetName()}]: {preview}");
        }
        catch (Exception ex)
        {
            logger?.Warn($"[Cerebrum] ExportMetadataJson failed for {label}: {ex.Message}");
        }
    }

    private static string? TryReadFirstStringOrObjectName(UObject target, string[] propertyNames, ILogger? logger)
    {
        foreach (string prop in propertyNames)
        {
            try
            {
                if (target.TryGetStringProperty(prop, out string strVal) && !string.IsNullOrWhiteSpace(strVal))
                {
                    return strVal.Trim();
                }

                UObject? objVal = target.GetObjectProperty(prop);
                if (objVal != null && objVal.IsValid)
                {
                    string objName = objVal.GetName();
                    if (!string.IsNullOrWhiteSpace(objName))
                    {
                        return FormatDisplayName(objName);
                    }
                }
            }
            catch (Exception ex)
            {
                logger?.Debug($"[Cerebrum] Could not read optional property '{prop}': {ex.Message}");
            }
        }

        return null;
    }

    private static string? TryExtractGender(UObject npcObj, ILogger? logger)
    {
        foreach (string prop in GenderPropertyCandidates)
        {
            try
            {
                if (npcObj.TryGetStringProperty(prop, out string strVal) && !string.IsNullOrWhiteSpace(strVal))
                {
                    return strVal.Trim();
                }

                if (npcObj.TryGetProperty<byte>(prop, out byte enumVal))
                {
                    return enumVal switch
                    {
                        0 => "Male",
                        1 => "Female",
                        _ => null
                    };
                }
            }
            catch (Exception ex)
            {
                logger?.Debug($"[Cerebrum] Could not read gender property '{prop}': {ex.Message}");
            }
        }

        return null;
    }

    private static string? TryGetChildWidgetTextSafe(UObject dialogue, string widgetPropertyName, ILogger? logger)
    {
        try
        {
            UObject? widget = dialogue.GetObjectProperty(widgetPropertyName);
            if (widget == null || !widget.IsValid)
            {
                return null;
            }

            string? text = widget.GetWidgetText();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch (Exception ex)
        {
            logger?.Debug($"[Cerebrum] Could not read widget text '{widgetPropertyName}': {ex.Message}");
            return null;
        }
    }

    private static UObject? TryGetFirstObjectPropertySafe(
        UObject target,
        string[] propertyNames,
        out string? matchedPropertyName,
        ILogger? logger)
    {
        foreach (string propName in propertyNames)
        {
            UObject? candidate = TryGetObjectPropertySafe(target, propName, logger);
            if (candidate != null && candidate.IsValid)
            {
                matchedPropertyName = propName;
                return candidate;
            }
        }

        matchedPropertyName = null;
        return null;
    }

    private static UObject? TryGetObjectPropertySafe(UObject target, string propertyName, ILogger? logger)
    {
        try
        {
            return target.GetObjectProperty(propertyName);
        }
        catch (Exception ex)
        {
            logger?.Debug($"[Cerebrum] Could not read object property '{propertyName}': {ex.Message}");
            return null;
        }
    }

    private static bool TryGetIntPropertySafe(UObject target, string propertyName, out int value, ILogger? logger)
    {
        try
        {
            return target.TryGetProperty(propertyName, out value);
        }
        catch (Exception ex)
        {
            logger?.Debug($"[Cerebrum] Could not read int property '{propertyName}': {ex.Message}");
            value = 0;
            return false;
        }
    }

    private static bool TryParseUnsignedInt(string? text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        Match match = UnsignedIntRegex().Match(text);
        if (!match.Success)
        {
            return false;
        }

        return int.TryParse(match.Value, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseLeadingInt(string? text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        Match match = LeadingIntRegex().Match(text);
        if (!match.Success)
        {
            return false;
        }

        return int.TryParse(match.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static string BuildFallbackNpcIdFromName(string displayName)
    {
        string normalized = NonAlphaNumRegex().Replace(displayName.Trim().ToLowerInvariant(), "_").Trim('_');
        return string.IsNullOrWhiteSpace(normalized) ? DefaultNpcId : $"npc_{normalized}";
    }

    internal static string FormatDisplayName(string rawNpcName)
    {
        if (string.IsNullOrWhiteSpace(rawNpcName))
        {
            return DefaultDisplayName;
        }

        string cleaned = rawNpcName.Trim();

        // Strip common Unreal Blueprint/Actor prefixes and instance suffixes (e.g. BP_NPC_Alwin_C_0 -> Alwin).
        cleaned = PrefixRegex().Replace(cleaned, string.Empty);
        cleaned = SuffixRegex().Replace(cleaned, string.Empty);
        cleaned = cleaned.Replace('_', ' ').Trim();

        return string.IsNullOrWhiteSpace(cleaned) ? rawNpcName.Trim() : cleaned;
    }

    [GeneratedRegex(@"^(Default__|BP_|NPC_)+", RegexOptions.IgnoreCase)]
    private static partial Regex PrefixRegex();

    [GeneratedRegex(@"(_C)?(_\d+)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SuffixRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex UnsignedIntRegex();

    [GeneratedRegex(@"-?\d+")]
    private static partial Regex LeadingIntRegex();

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+")]
    private static partial Regex NonAlphaNumRegex();
}
