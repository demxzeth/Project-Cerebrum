using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cerebrum.Core.Contracts;

namespace Cerebrum.Core.Tools;

public static partial class ToolCallParser
{
    public const string AdjustAffectionTool = "adjust_affection";
    public const string AdjustMoodTool = "adjust_mood";
    public const string RememberPlayerNameTool = "remember_player_name";
    public const string TriggerVanillaReplyTool = "trigger_vanilla_reply";

    public const string GiveCoinsTool = "give_coins";
    public const string RequestCoinsTool = "request_coins";
    public const string GiveItemTool = "give_item";
    public const string TakeItemTool = "take_item";
    public const string CarryItemsTool = "carry_items_for_player";
    public const string ReturnCarriedItemsTool = "return_carried_items";
    public const string UnloadCarriedItemsTool = "unload_carried_items";
    public const string BargainPriceTool = "bargain_price_modifier";

    public const string FollowPlayerTool = "follow_player";
    public const string StopFollowingTool = "stop_following";
    public const string LeadPlayerTool = "lead_player_to_target";
    public const string PlayEmoteTool = "play_emote";

    public const string CreateFavorQuestTool = "create_favor_quest";
    public const string CompleteFavorQuestTool = "complete_favor_quest";
    public const string AssignWorkplaceTool = "assign_workplace";
    public const string SetProductionFocusTool = "set_production_focus";
    public const string TakeLoanTool = "take_loan";
    public const string RepayLoanTool = "repay_loan";
    public const string ResolveIncidentTool = "resolve_incident";
    public const string ConditionalRecruitTool = "conditional_recruit";
    public const string MentorHeirTool = "mentor_heir";

    private static readonly HashSet<string> KnownToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        AdjustAffectionTool,
        AdjustMoodTool,
        RememberPlayerNameTool,
        TriggerVanillaReplyTool,
        GiveCoinsTool,
        RequestCoinsTool,
        GiveItemTool,
        TakeItemTool,
        CarryItemsTool,
        ReturnCarriedItemsTool,
        UnloadCarriedItemsTool,
        BargainPriceTool,
        FollowPlayerTool,
        StopFollowingTool,
        LeadPlayerTool,
        PlayEmoteTool,
        CreateFavorQuestTool,
        CompleteFavorQuestTool,
        AssignWorkplaceTool,
        SetProductionFocusTool,
        TakeLoanTool,
        RepayLoanTool,
        ResolveIncidentTool,
        ConditionalRecruitTool,
        MentorHeirTool
    };

    public static ParsedAssistantReply Parse(string? rawReply)
    {
        if (string.IsNullOrWhiteSpace(rawReply))
        {
            return new ParsedAssistantReply(string.Empty, Array.Empty<ToolCallRequest>());
        }

        var toolCalls = new List<ToolCallRequest>();
        var removeRanges = new List<(int Start, int End)>();

        // Some models leak tool calls as bracket tags in visible text, e.g. "[play_emote:nod]".
        foreach (Match bracketMatch in BracketToolCallRegex().Matches(rawReply))
        {
            string bracketName = bracketMatch.Groups["name"].Value.Trim().ToLowerInvariant();
            if (!KnownToolNames.Contains(bracketName))
            {
                continue;
            }

            string bracketArg = bracketMatch.Groups["arg"].Success
                ? bracketMatch.Groups["arg"].Value.Trim()
                : bracketMatch.Groups["arg2"].Success
                    ? bracketMatch.Groups["arg2"].Value.Trim()
                    : string.Empty;
            ToolCallRequest? bracketCall = BuildBracketToolCall(bracketName, bracketArg);
            if (bracketCall is not null)
            {
                toolCalls.Add(bracketCall);
            }

            removeRanges.Add((bracketMatch.Index, bracketMatch.Index + bracketMatch.Length));
        }

        foreach (Match xmlMatch in XmlToolCallBlockRegex().Matches(rawReply))
        {
            removeRanges.Add((xmlMatch.Index, xmlMatch.Index + xmlMatch.Length));
        }

        var index = 0;
        while (index < rawReply.Length)
        {
            var openBrace = rawReply.IndexOf('{', index);
            if (openBrace < 0)
            {
                break;
            }

            var closeBrace = FindMatchingBrace(rawReply, openBrace);
            if (closeBrace < 0)
            {
                index = openBrace + 1;
                continue;
            }

            var candidateJson = rawReply.Substring(openBrace, closeBrace - openBrace + 1);
            if (TryParseActionJson(candidateJson, out var parsedTool) && parsedTool is not null)
            {
                toolCalls.Add(parsedTool);
                removeRanges.Add((openBrace, closeBrace + 1));
                index = closeBrace + 1;
            }
            else
            {
                index = openBrace + 1;
            }
        }

        if (removeRanges.Count == 0)
        {
            return new ParsedAssistantReply(rawReply.Trim(), toolCalls);
        }

        removeRanges.Sort((a, b) => a.Start.CompareTo(b.Start));
        var mergedRanges = new List<(int Start, int End)>(removeRanges.Count);
        foreach (var range in removeRanges)
        {
            if (mergedRanges.Count > 0 && range.Start <= mergedRanges[^1].End)
            {
                var last = mergedRanges[^1];
                mergedRanges[^1] = (last.Start, Math.Max(last.End, range.End));
            }
            else
            {
                mergedRanges.Add(range);
            }
        }

        var visibleBuilder = new StringBuilder(rawReply.Length);
        var cursor = 0;
        foreach (var (start, end) in mergedRanges)
        {
            if (start > cursor)
            {
                visibleBuilder.Append(rawReply, cursor, start - cursor);
            }

            cursor = Math.Max(cursor, end);
        }

        if (cursor < rawReply.Length)
        {
            visibleBuilder.Append(rawReply, cursor, rawReply.Length - cursor);
        }

        var cleanedVisible = CleanupVisibleText(visibleBuilder.ToString());
        return new ParsedAssistantReply(cleanedVisible, toolCalls);
    }

    public static IReadOnlyList<ToolCallRequest> FromNativeToolCalls(IReadOnlyList<LlmToolCallPayload>? payloads)
    {
        if (payloads is null || payloads.Count == 0)
        {
            return Array.Empty<ToolCallRequest>();
        }

        var result = new List<ToolCallRequest>(payloads.Count);
        foreach (var payload in payloads)
        {
            if (payload is null || string.IsNullOrWhiteSpace(payload.Name))
            {
                continue;
            }

            var actionName = payload.Name.Trim().ToLowerInvariant();
            var rawArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (payload.Arguments is not null)
            {
                foreach (var kvp in payload.Arguments)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key))
                    {
                        rawArgs[kvp.Key.Trim()] = kvp.Value ?? string.Empty;
                    }
                }
            }

            var request = BuildSupportedToolCall(actionName, rawArgs);
            if (request is not null)
            {
                result.Add(request);
            }
        }

        return result;
    }

    public static IReadOnlyList<ToolCallRequest> MergeAndDeduplicate(
        IReadOnlyList<ToolCallRequest>? textToolCalls,
        IReadOnlyList<ToolCallRequest>? nativeToolCalls)
    {
        var merged = new List<ToolCallRequest>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (nativeToolCalls is not null)
        {
            foreach (var call in nativeToolCalls)
            {
                if (call is not null && !string.IsNullOrWhiteSpace(call.Name) && seenNames.Add(call.Name))
                {
                    merged.Add(call);
                }
            }
        }

        if (textToolCalls is not null)
        {
            foreach (var call in textToolCalls)
            {
                if (call is not null && !string.IsNullOrWhiteSpace(call.Name) && seenNames.Add(call.Name))
                {
                    merged.Add(call);
                }
            }
        }

        return merged;
    }

    public static bool ValidatePlayerName(string? rawName, out string sanitizedName)
    {
        sanitizedName = string.Empty;
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return false;
        }

        var trimmed = rawName.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 48)
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || ch is '[' or ']' or '<' or '>' or '{' or '}')
            {
                return false;
            }
        }

        if (trimmed.Contains("System:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("User:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("Assistant:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        sanitizedName = MultiSpaceRegex().Replace(trimmed, " ");
        return sanitizedName.Length is > 0 and <= 48;
    }

    private static int FindMatchingBrace(string text, int openIndex)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var i = openIndex; i < text.Length; i++)
        {
            var ch = text[i];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// Strips complete or partial leaked tool-call markup from text that is shown while streaming.
    /// Handles bracket tags such as <c>[play_emote: cheer]</c>, XML tool blocks and trailing JSON actions.
    /// </summary>
    public static string StripToolCallPreview(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string stripped = BracketToolCallRegex().Replace(
            text,
            match => KnownToolNames.Contains(match.Groups["name"].Value)
                ? string.Empty
                : match.Value);

        stripped = XmlToolCallBlockRegex().Replace(stripped, string.Empty);

        // Hide an incomplete bracket tag at the end of the current stream chunk (e.g. "[play_emote: ch").
        int lastOpenBracket = stripped.LastIndexOf('[');
        if (lastOpenBracket >= 0 &&
            stripped.IndexOf(']', lastOpenBracket) < 0 &&
            stripped.IndexOf('\n', lastOpenBracket) < 0)
        {
            string tail = stripped[(lastOpenBracket + 1)..];
            int separator = tail.IndexOfAny([':', '=', '(']);
            string namePart = (separator >= 0 ? tail[..separator] : tail).Trim();
            if (namePart.Length > 0 &&
                (separator >= 0 || namePart.Length >= 2) &&
                KnownToolNames.Any(known => known.StartsWith(namePart, StringComparison.OrdinalIgnoreCase)))
            {
                stripped = stripped[..lastOpenBracket];
            }
        }

        // Hide an incomplete XML tool block at the end of the current stream chunk.
        int xmlStart = LastIndexOfXmlTagStart(stripped);
        if (xmlStart >= 0 && stripped.IndexOf("</", xmlStart, StringComparison.Ordinal) < 0)
        {
            stripped = stripped[..xmlStart];
        }

        int jsonIdx = stripped.IndexOf("{\"action\"", StringComparison.OrdinalIgnoreCase);
        if (jsonIdx < 0)
        {
            jsonIdx = stripped.IndexOf("```json", StringComparison.OrdinalIgnoreCase);
        }
        if (jsonIdx < 0)
        {
            jsonIdx = stripped.IndexOf("```", StringComparison.Ordinal);
        }

        if (jsonIdx >= 0)
        {
            stripped = stripped[..jsonIdx];
        }

        stripped = SpaceBeforePunctuationRegex().Replace(stripped, "$1");
        stripped = MultiSpaceRegex().Replace(stripped, " ");
        return stripped.TrimEnd();
    }

    private static int LastIndexOfXmlTagStart(string text)
    {
        string[] tags = ["<tool_call", "<function_call", "<tool_use", "<tool>"];
        int best = -1;
        foreach (string tag in tags)
        {
            int idx = text.LastIndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (idx > best)
            {
                best = idx;
            }
        }

        return best;
    }

    private static ToolCallRequest? BuildBracketToolCall(string actionName, string rawArg)
    {
        var rawArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string arg = (rawArg ?? string.Empty).Trim();
        if (arg.Length > 0)
        {
            if (arg.StartsWith('{') && arg.EndsWith('}'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(arg);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            rawArgs[prop.Name] = ExtractScalarString(prop.Value);
                        }
                    }
                }
                catch (JsonException)
                {
                    return null;
                }
            }
            else if (arg.Contains('='))
            {
                foreach (string segment in Regex.Split(arg, @"\s*[,;]\s*"))
                {
                    int eq = segment.IndexOf('=');
                    if (eq > 0)
                    {
                        rawArgs[segment[..eq].Trim()] = segment[(eq + 1)..].Trim();
                    }
                }
            }
            else
            {
                string? singleKey = actionName switch
                {
                    PlayEmoteTool => "emote",
                    TriggerVanillaReplyTool => "reply_hint",
                    RememberPlayerNameTool => "name",
                    AdjustAffectionTool or AdjustMoodTool => "delta",
                    GiveCoinsTool or RequestCoinsTool or TakeLoanTool => "amount",
                    GiveItemTool or TakeItemTool or CarryItemsTool or CreateFavorQuestTool => "item",
                    BargainPriceTool => "percent",
                    LeadPlayerTool => "target",
                    AssignWorkplaceTool or SetProductionFocusTool => "building",
                    FollowPlayerTool => "mode",
                    ResolveIncidentTool => "verdict",
                    MentorHeirTool => "skill",
                    _ => null
                };

                if (singleKey is not null)
                {
                    rawArgs[singleKey] = arg;
                }
            }
        }

        return BuildSupportedToolCall(actionName, rawArgs);
    }

    private static bool TryParseActionJson(string json, out ToolCallRequest? toolCall)
    {
        toolCall = null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("action", out var actionProp) ||
                actionProp.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var actionName = (actionProp.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            if (actionName.Length == 0)
            {
                return false;
            }

            var rawArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in argsProp.EnumerateObject())
                {
                    rawArgs[prop.Name] = ExtractScalarString(prop.Value);
                }
            }

            toolCall = BuildSupportedToolCall(actionName, rawArgs);
            return toolCall is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static ToolCallRequest? BuildSupportedToolCall(
        string actionName,
        Dictionary<string, string> rawArgs)
    {
        switch (actionName)
        {
            case AdjustAffectionTool:
            {
                if (!rawArgs.TryGetValue("delta", out var deltaRaw) ||
                    !int.TryParse(deltaRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var delta))
                {
                    return null;
                }

                delta = Math.Clamp(delta, -10, 10);
                if (delta == 0)
                {
                    return null;
                }

                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["delta"] = delta.ToString(CultureInfo.InvariantCulture)
                };

                if (rawArgs.TryGetValue("reason", out var reason) && !string.IsNullOrWhiteSpace(reason))
                {
                    args["reason"] = reason.Trim();
                }

                return new ToolCallRequest(
                    Name: AdjustAffectionTool,
                    Arguments: args,
                    RequiresConfirmation: false);
            }

            case AdjustMoodTool:
            {
                if (!rawArgs.TryGetValue("delta", out var deltaRaw) ||
                    !int.TryParse(deltaRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var delta))
                {
                    return null;
                }

                delta = Math.Clamp(delta, -15, 15);
                if (delta == 0)
                {
                    return null;
                }

                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["delta"] = delta.ToString(CultureInfo.InvariantCulture)
                };

                if (rawArgs.TryGetValue("reason", out var reason) && !string.IsNullOrWhiteSpace(reason))
                {
                    args["reason"] = reason.Trim();
                }

                return new ToolCallRequest(
                    Name: AdjustMoodTool,
                    Arguments: args,
                    RequiresConfirmation: false);
            }

            case RememberPlayerNameTool:
            {
                if (!rawArgs.TryGetValue("name", out var name) || !ValidatePlayerName(name, out var sanitizedName))
                {
                    return null;
                }

                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["name"] = sanitizedName
                };

                return new ToolCallRequest(
                    Name: RememberPlayerNameTool,
                    Arguments: args,
                    RequiresConfirmation: false);
            }

            case TriggerVanillaReplyTool:
            {
                if (!rawArgs.TryGetValue("reply_hint", out var hint) || string.IsNullOrWhiteSpace(hint))
                {
                    return null;
                }

                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["reply_hint"] = hint.Trim()
                };

                return new ToolCallRequest(
                    Name: TriggerVanillaReplyTool,
                    Arguments: args,
                    RequiresConfirmation: false);
            }

            case GiveCoinsTool:
            {
                if (!rawArgs.TryGetValue("amount", out var amountRaw) ||
                    !int.TryParse(amountRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) ||
                    amount <= 0)
                {
                    return null;
                }

                amount = Math.Clamp(amount, 1, 120);
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["amount"] = amount.ToString(CultureInfo.InvariantCulture)
                };
                return new ToolCallRequest(GiveCoinsTool, args, RequiresConfirmation: false);
            }

            case RequestCoinsTool:
            {
                if (!rawArgs.TryGetValue("amount", out var amountRaw) ||
                    !int.TryParse(amountRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) ||
                    amount <= 0)
                {
                    return null;
                }

                amount = Math.Clamp(amount, 1, 1000);
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["amount"] = amount.ToString(CultureInfo.InvariantCulture)
                };
                return new ToolCallRequest(RequestCoinsTool, args, RequiresConfirmation: false);
            }

            case GiveItemTool:
            {
                if (!rawArgs.TryGetValue("item", out var item) || string.IsNullOrWhiteSpace(item))
                {
                    return null;
                }

                int count = 1;
                if (rawArgs.TryGetValue("count", out var countRaw) &&
                    int.TryParse(countRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount))
                {
                    count = parsedCount;
                }

                count = Math.Clamp(count, 1, 10);
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["item"] = item.Trim(),
                    ["count"] = count.ToString(CultureInfo.InvariantCulture)
                };
                return new ToolCallRequest(GiveItemTool, args, RequiresConfirmation: false);
            }

            case TakeItemTool:
            {
                if (!rawArgs.TryGetValue("item", out var item) || string.IsNullOrWhiteSpace(item))
                {
                    return null;
                }

                int count = 1;
                if (rawArgs.TryGetValue("count", out var countRaw) &&
                    int.TryParse(countRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount))
                {
                    count = parsedCount;
                }

                count = Math.Clamp(count, 1, 30);
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["item"] = item.Trim(),
                    ["count"] = count.ToString(CultureInfo.InvariantCulture)
                };
                return new ToolCallRequest(TakeItemTool, args, RequiresConfirmation: false);
            }

            case CarryItemsTool:
            {
                if (!rawArgs.TryGetValue("item", out var item) || string.IsNullOrWhiteSpace(item))
                {
                    return null;
                }

                int count = 1;
                if (rawArgs.TryGetValue("count", out var countRaw) &&
                    int.TryParse(countRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount))
                {
                    count = parsedCount;
                }

                count = Math.Clamp(count, 1, 50);
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["item"] = item.Trim(),
                    ["count"] = count.ToString(CultureInfo.InvariantCulture)
                };
                return new ToolCallRequest(CarryItemsTool, args, RequiresConfirmation: false);
            }

            case ReturnCarriedItemsTool:
                return new ToolCallRequest(ReturnCarriedItemsTool, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), RequiresConfirmation: false);

            case UnloadCarriedItemsTool:
                return new ToolCallRequest(UnloadCarriedItemsTool, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), RequiresConfirmation: false);

            case BargainPriceTool:
            {
                if (!rawArgs.TryGetValue("percent", out var pctRaw) ||
                    !int.TryParse(pctRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pct))
                {
                    return null;
                }

                pct = Math.Clamp(pct, -25, 35);
                if (pct == 0)
                {
                    return null;
                }

                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["percent"] = pct.ToString(CultureInfo.InvariantCulture)
                };
                return new ToolCallRequest(BargainPriceTool, args, RequiresConfirmation: false);
            }

            case FollowPlayerTool:
            {
                string mode = rawArgs.TryGetValue("mode", out var rawMode) && !string.IsNullOrWhiteSpace(rawMode)
                    ? rawMode.Trim().ToLowerInvariant()
                    : "follow";
                if (mode is not ("follow" or "hunt" or "guard"))
                {
                    mode = "follow";
                }

                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mode"] = mode
                };
                return new ToolCallRequest(FollowPlayerTool, args, RequiresConfirmation: false);
            }

            case StopFollowingTool:
                return new ToolCallRequest(StopFollowingTool, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), RequiresConfirmation: false);

            case LeadPlayerTool:
            {
                if (!rawArgs.TryGetValue("target", out var target) || string.IsNullOrWhiteSpace(target))
                {
                    return null;
                }

                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["target"] = target.Trim()
                };
                return new ToolCallRequest(LeadPlayerTool, args, RequiresConfirmation: false);
            }

            case PlayEmoteTool:
            {
                if (!rawArgs.TryGetValue("emote", out var rawEmote) || string.IsNullOrWhiteSpace(rawEmote))
                {
                    return null;
                }

                string emote = rawEmote.Trim().ToLowerInvariant();
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["emote"] = emote
                };
                return new ToolCallRequest(PlayEmoteTool, args, RequiresConfirmation: false);
            }

            case CreateFavorQuestTool:
            {
                if (!rawArgs.TryGetValue("item", out var item) || string.IsNullOrWhiteSpace(item))
                {
                    return null;
                }

                int count = rawArgs.TryGetValue("count", out var countRaw) && int.TryParse(countRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pc) ? pc : 5;
                int rewardCoins = rawArgs.TryGetValue("reward_coins", out var rcRaw) && int.TryParse(rcRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pr) ? pr : 40;
                int days = rawArgs.TryGetValue("days", out var daysRaw) && int.TryParse(daysRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pd) ? pd : 2;

                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["item"] = item.Trim(),
                    ["count"] = Math.Clamp(count, 1, 30).ToString(CultureInfo.InvariantCulture),
                    ["reward_coins"] = Math.Clamp(rewardCoins, 10, 300).ToString(CultureInfo.InvariantCulture),
                    ["days"] = Math.Clamp(days, 1, 3).ToString(CultureInfo.InvariantCulture)
                };
                return new ToolCallRequest(CreateFavorQuestTool, args, RequiresConfirmation: false);
            }

            case CompleteFavorQuestTool:
                return new ToolCallRequest(CompleteFavorQuestTool, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), RequiresConfirmation: false);

            case AssignWorkplaceTool:
            {
                if (!rawArgs.TryGetValue("building", out var building) || string.IsNullOrWhiteSpace(building))
                {
                    return null;
                }

                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["building"] = building.Trim()
                };
                return new ToolCallRequest(AssignWorkplaceTool, args, RequiresConfirmation: false);
            }

            case SetProductionFocusTool:
            {
                if (!rawArgs.TryGetValue("building", out var building) || string.IsNullOrWhiteSpace(building) ||
                    !rawArgs.TryGetValue("item", out var item) || string.IsNullOrWhiteSpace(item))
                {
                    return null;
                }

                int intensity = rawArgs.TryGetValue("intensity", out var intRaw) && int.TryParse(intRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pi) ? pi : 80;
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["building"] = building.Trim(),
                    ["item"] = item.Trim(),
                    ["intensity"] = Math.Clamp(intensity, 0, 100).ToString(CultureInfo.InvariantCulture)
                };
                return new ToolCallRequest(SetProductionFocusTool, args, RequiresConfirmation: false);
            }

            case TakeLoanTool:
            {
                if (!rawArgs.TryGetValue("amount", out var amtRaw) ||
                    !int.TryParse(amtRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amt) ||
                    amt <= 0)
                {
                    return null;
                }

                int pct = rawArgs.TryGetValue("interest_percent", out var pctRaw) && int.TryParse(pctRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pp) ? pp : 20;
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["amount"] = Math.Clamp(amt, 20, 500).ToString(CultureInfo.InvariantCulture),
                    ["interest_percent"] = Math.Clamp(pct, 15, 25).ToString(CultureInfo.InvariantCulture)
                };
                return new ToolCallRequest(TakeLoanTool, args, RequiresConfirmation: false);
            }

            case RepayLoanTool:
                return new ToolCallRequest(RepayLoanTool, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), RequiresConfirmation: false);

            case ResolveIncidentTool:
            {
                string verdict = rawArgs.TryGetValue("verdict", out var v) && !string.IsNullOrWhiteSpace(v)
                    ? v.Trim().ToLowerInvariant()
                    : "reprimand";
                if (verdict is not ("forgive" or "fine" or "reprimand"))
                {
                    verdict = "reprimand";
                }

                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["verdict"] = verdict
                };
                return new ToolCallRequest(ResolveIncidentTool, args, RequiresConfirmation: false);
            }

            case ConditionalRecruitTool:
                return new ToolCallRequest(ConditionalRecruitTool, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), RequiresConfirmation: false);

            case MentorHeirTool:
            {
                string skill = rawArgs.TryGetValue("skill", out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : "survival";
                string trait = rawArgs.TryGetValue("trait", out var t) && !string.IsNullOrWhiteSpace(t) ? t.Trim() : "attentive";
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["skill"] = skill,
                    ["trait"] = trait
                };
                return new ToolCallRequest(MentorHeirTool, args, RequiresConfirmation: false);
            }

            default:
                return null;
        }
    }

    private static string ExtractScalarString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        _ => element.GetRawText()
    };

    private static string CleanupVisibleText(string text)
    {
        // Strip empty markdown code fences that only wrapped extracted JSON blocks.
        var cleaned = EmptyCodeFenceRegex().Replace(text, string.Empty);
        cleaned = ExcessiveNewlinesRegex().Replace(cleaned, "\n\n");
        cleaned = SpaceBeforePunctuationRegex().Replace(cleaned, "$1");

        var lines = cleaned.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = MultiSpaceRegex().Replace(lines[i], " ").Trim(' ', '\t', '\r');
        }

        return string.Join("\n", lines).Trim();
    }

    [GeneratedRegex(@"\[(?<name>[a-zA-Z_][a-zA-Z0-9_]*)(?:\s*[:=]\s*(?<arg>[^\]\r\n]*)|\(\s*(?<arg2>[^\)\r\n]*)\s*\))?\]", RegexOptions.CultureInvariant)]
    private static partial Regex BracketToolCallRegex();

    [GeneratedRegex(@"(?is)<(?:tool_call|function_call|tool_use|tool)\b[^>]*>.*?</(?:tool_call|function_call|tool_use|tool)>", RegexOptions.CultureInvariant)]
    private static partial Regex XmlToolCallBlockRegex();

    [GeneratedRegex(@"```[a-zA-Z0-9_-]*\s*```", RegexOptions.CultureInvariant)]
    private static partial Regex EmptyCodeFenceRegex();

    [GeneratedRegex(@"(\r?\n){3,}", RegexOptions.CultureInvariant)]
    private static partial Regex ExcessiveNewlinesRegex();

    [GeneratedRegex(@"[ \t]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"[ \t]+([,.;:!?])", RegexOptions.CultureInvariant)]
    private static partial Regex SpaceBeforePunctuationRegex();
}
