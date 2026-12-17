using Longhouse.Core;
using Longhouse.UE5;

namespace Cerebrum.Mod;

/// <summary>
/// Centralizes Medieval Dynasty UE 4.27 Blueprint class, widget, property, and UFunction names
/// and performs a one-time compatibility check on first dialogue construction.
/// </summary>
public static class UeCompatibility
{
    public const string DialogueClassName = "UI_Dialogue_C";
    public const string ReplyClassName = "UI_Reply_C";
    public const string ChatterTextClassSubstring = "ChatterText";

    public const string ConstructShortName = "Construct";
    public const string DestructFunction = "Function /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C.Destruct";
    public const string MouseSelectReplyFunction = "Function /Game/Blueprints/UI/Dialogue/UI_Dialogue.UI_Dialogue_C.MouseSelectReply";
    public const string ReplyButtonHoveredFunction =
        "Function /Game/Blueprints/UI/Dialogue/UI_Reply.UI_Reply_C.BndEvt__ButtonReply_K2Node_ComponentBoundEvent_0_OnButtonHoverEvent__DelegateSignature";
    public const string ReplyButtonClickedFunction =
        "Function /Game/Blueprints/UI/Dialogue/UI_Reply.UI_Reply_C.BndEvt__Button_52_K2Node_ComponentBoundEvent_39_OnButtonClickedEvent__DelegateSignature";

    public const string SetNpcTextFunction = "SetNPCText";
    public const string SimulateClickFunction = "SimulateClick";

    public const string PropNpcText = "NPCText";
    public const string PropSpeakerName = "SpeakerName";
    public const string PropPlayerResponseBox = "PlayerResponseBox";
    public const string PropPlayerResponseVerticalBox = "PlayerResponseVerticalBox";
    public const string PropCanvasPanel0 = "CanvasPanel_0";
    public const string PropNpcReference = "NPCReference";
    public const string PropAffection = "Affection";
    public const string PropMood = "Mood";
    public const string PropTextBlock = "TextBlock";
    public const string PropNumber = "Number";
    public const string PropTextBlock122 = "TextBlock_122";
    public const string PropTCoins = "T_Coins";
    public const string PropTCoinsStart = "T_Coins_Start";
    public const string PropTCoinsEnd = "T_Coins_End";
    public const string PropSelectedReplyBackgroundSmall = "SelectedReplyBackgroundSmall";
    public const string PropSelectedReplyBackground = "SelectedReplyBackground";
    public const string PropSelectionIcon = "Img_SelectionIcon_1";
    public const string PropIsConfirmBlocked = "IsConfirmBlocked";
    public const string PropTxtChatter = "txt_Chatter";

    private static int _dialogueChecked;

    public static void CheckDialogueWidgetsOnce(UObject dialogue, ILogger logger)
    {
        if (Interlocked.CompareExchange(ref _dialogueChecked, 1, 0) != 0 || !dialogue.IsValid)
        {
            return;
        }

        try
        {
            bool hasNpcText = HasValidProperty(dialogue, PropNpcText);
            bool hasSpeakerName = HasValidProperty(dialogue, PropSpeakerName);
            bool hasResponseBox = HasValidProperty(dialogue, PropPlayerResponseBox);
            bool hasResponseVBox = HasValidProperty(dialogue, PropPlayerResponseVerticalBox);

            logger.Info(
                $"[Cerebrum][UE] Compatibility check on {DialogueClassName}: " +
                $"{PropNpcText}={hasNpcText}, {PropSpeakerName}={hasSpeakerName}, " +
                $"{PropPlayerResponseBox}={hasResponseBox}, {PropPlayerResponseVerticalBox}={hasResponseVBox}.");

            if (!hasNpcText || !hasResponseVBox)
            {
                logger.Warn(
                    "[Cerebrum][UE] One or more critical UI_Dialogue_C widgets are missing; " +
                    "game update may have changed widget bindings.");
            }
        }
        catch (Exception ex)
        {
            logger.Warn($"[Cerebrum][UE] Compatibility check failed: {ex.Message}");
        }
    }

    private static bool HasValidProperty(UObject obj, string propName)
    {
        UObject? prop = obj.GetObjectProperty(propName);
        return prop != null && prop.IsValid;
    }
}
