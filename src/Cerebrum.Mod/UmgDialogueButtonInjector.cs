using System.Runtime.InteropServices;
using Cerebrum.Core.Localization;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Cerebrum.Mod;

/// <summary>
/// Dynamically injects the top-level <c>[Project Cerebrum]</c> native <c>UI_Reply_C</c> button
/// and its collapsible 3-button submenu (<c>[PC] - Диалог</c>, <c>[PC - DEV] - Диалог</c>,
/// <c>Назад</c>) anchored above <c>PlayerResponseBox</c> inside the enclosing <c>CanvasPanel</c>
/// so vanilla reply indices (<c>0..N-1</c>) are never shifted.
/// </summary>
public sealed class UmgDialogueButtonInjector
{
    private const byte SlateVisible = 0;
    private const byte SlateCollapsed = 1;
    private const byte SlateHidden = 2;
    private const byte SlateHitTestInvisible = 3;

    private const float ButtonHeight = 42.0f;
    private const float ButtonBaseOffset = 48.0f;
    private const float ButtonPerReplyHeight = 40.0f;
    private const float SubmenuRowPitch = 72.0f;
    private const float WrappedLineExtraHeight = 30.0f;
    private const int EstimatedCharsPerLine = 40;
    private const float MaxButtonWidth = 460.0f;
    private const float DefaultButtonWidth = 460.0f;

    [StructLayout(LayoutKind.Sequential)]
    private struct UeLinearColor
    {
        public float R;
        public float G;
        public float B;
        public float A;

        public UeLinearColor(float r, float g, float b, float a)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UeVector2D
    {
        public float X;
        public float Y;

        public UeVector2D(float x, float y)
        {
            X = x;
            Y = y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UeAnchors
    {
        public UeVector2D Minimum;
        public UeVector2D Maximum;
    }

    private static nint _cachedWblCdoPtr;

    private nint _pcButtonPtr;
    private nint _pcButtonSlotPtr;
    private nint _pcButtonDialoguePtr;
    private nint _dialogOptionButtonPtr;
    private nint _dialogOptionSlotPtr;
    private nint _devOptionButtonPtr;
    private nint _devOptionSlotPtr;
    private nint _backOptionButtonPtr;
    private nint _backOptionSlotPtr;
    private nint _inputPromptButtonPtr;
    private nint _inputPromptSlotPtr;
    private nint _inspectedDialoguePtr;
    private nint _targetCanvasPtr;
    private UeAnchors _cachedBoxAnchors;
    private UeVector2D _cachedBoxAlign;
    private UeVector2D _cachedBoxSize;
    private float _cachedBoxPosX;
    private float _cachedBoxPosY;
    private bool _hasCachedBoxPos;
    private bool _attachedInCanvas;
    private int _lastPositionedHeight = -1;
    private nint _hoveredInjectedButtonPtr;
    private bool _pcButtonAttached;
    private volatile bool _isSubmenuOpen;
    private volatile bool _isInputMenuOpen;
    private volatile bool _isInjecting;

    public nint PcButtonPtr => _pcButtonPtr;
    public nint DialogOptionButtonPtr => _dialogOptionButtonPtr;
    public nint DevOptionButtonPtr => _devOptionButtonPtr;
    public nint BackOptionButtonPtr => _backOptionButtonPtr;
    public nint InputPromptButtonPtr => _inputPromptButtonPtr;
    public bool IsSubmenuOpen => _isSubmenuOpen;
    public bool IsInputMenuOpen => _isInputMenuOpen;
    public bool IsInjecting => _isInjecting;

    public bool IsInjectedButton(nint ptr) =>
        ptr != 0 &&
        (ptr == _pcButtonPtr ||
         ptr == _dialogOptionButtonPtr ||
         ptr == _devOptionButtonPtr ||
         ptr == _backOptionButtonPtr ||
         ptr == _inputPromptButtonPtr);

    public void Reset()
    {
        _pcButtonPtr = 0;
        _pcButtonSlotPtr = 0;
        _pcButtonDialoguePtr = 0;
        _dialogOptionButtonPtr = 0;
        _dialogOptionSlotPtr = 0;
        _devOptionButtonPtr = 0;
        _devOptionSlotPtr = 0;
        _backOptionButtonPtr = 0;
        _backOptionSlotPtr = 0;
        _inputPromptButtonPtr = 0;
        _inputPromptSlotPtr = 0;
        _inspectedDialoguePtr = 0;
        _targetCanvasPtr = 0;
        _cachedBoxAnchors = default;
        _cachedBoxAlign = default;
        _cachedBoxSize = default;
        _cachedBoxPosX = 0.0f;
        _cachedBoxPosY = 0.0f;
        _hasCachedBoxPos = false;
        _attachedInCanvas = false;
        _lastPositionedHeight = -1;
        _hoveredInjectedButtonPtr = 0;
        _pcButtonAttached = false;
        _isSubmenuOpen = false;
        _isInputMenuOpen = false;
        _isInjecting = false;
    }

    public void SetHoveredInjectedButton(nint buttonPtr)
    {
        if (buttonPtr == 0 || !IsInjectedButton(buttonPtr))
        {
            ClearInjectedHover();
            return;
        }

        if (_hoveredInjectedButtonPtr == buttonPtr)
        {
            ApplyButtonHoverVisual(buttonPtr, hovered: true);
            return;
        }

        nint previous = _hoveredInjectedButtonPtr;
        _hoveredInjectedButtonPtr = buttonPtr;
        if (previous != 0)
        {
            ApplyButtonHoverVisual(previous, hovered: false);
        }

        ApplyButtonHoverVisual(buttonPtr, hovered: true);
    }

    public void ClearInjectedHover()
    {
        nint previous = _hoveredInjectedButtonPtr;
        _hoveredInjectedButtonPtr = 0;
        if (previous != 0)
        {
            ApplyButtonHoverVisual(previous, hovered: false);
        }
    }

    public void ReapplyInjectedButtonText(nint buttonPtr, string? language, ILogger logger)
    {
        if (buttonPtr == 0)
        {
            return;
        }

        string? label = null;
        if (buttonPtr == _pcButtonPtr)
        {
            label = CerebrumStrings.Get(language, "MenuButtonLabel");
        }
        else if (buttonPtr == _dialogOptionButtonPtr)
        {
            label = CerebrumStrings.Get(language, "DialogButtonLabel");
        }
        else if (buttonPtr == _devOptionButtonPtr)
        {
            label = CerebrumStrings.Get(language, "DevDialogButtonLabel");
        }
        else if (buttonPtr == _backOptionButtonPtr)
        {
            label = CerebrumStrings.Get(language, "BackButtonLabel");
        }
        else if (buttonPtr == _inputPromptButtonPtr)
        {
            label = CerebrumStrings.Get(language, "InputPromptPlaceholderButton");
        }

        if (label != null)
        {
            ConfigureButtonText(new UObject(buttonPtr), label, logger);
        }
    }

    /// <summary>
    /// Logs the text widget properties of a vanilla <c>UI_Reply_C</c> once per dialogue session.
    /// </summary>
    public void InspectVanillaReplyForDiagnostics(nint dialoguePtr, UObject vanillaReply, ILogger logger)
    {
        if (dialoguePtr == 0 || !vanillaReply.IsValid || _inspectedDialoguePtr == dialoguePtr)
        {
            return;
        }

        _inspectedDialoguePtr = dialoguePtr;

        try
        {
            string? numberText = TryReadChildText(vanillaReply, "Number");
            string? textBlockText = TryReadChildText(vanillaReply, "TextBlock");
            string? textBlock122Text = TryReadChildText(vanillaReply, "TextBlock_122");
            string? coinsText = TryReadChildText(vanillaReply, "T_Coins");

            logger.Info(
                $"[Cerebrum] Vanilla UI_Reply_C (0x{vanillaReply.Address:X}) diagnostics: " +
                $"Number='{numberText ?? "<null>"}', TextBlock='{textBlockText ?? "<null>"}', " +
                $"TextBlock_122='{textBlock122Text ?? "<null>"}', T_Coins='{coinsText ?? "<null>"}'.");
        }
        catch (Exception ex)
        {
            logger.Warn($"[Cerebrum] InspectVanillaReplyForDiagnostics error: {ex.Message}");
        }
    }

    /// <summary>
    /// Ensures the <c>[PC] - Диалог</c> button exists and is anchored above <c>PlayerResponseBox</c>
    /// in its parent <c>CanvasPanel</c> (or appended to the end of <c>PlayerResponseVerticalBox</c> as fallback).
    /// Never modifies vanilla reply indices <c>0..N-1</c>.
    /// Must only be called on the UE4 Game Thread.
    /// </summary>
    public unsafe bool EnsurePcDialogueButtonAtTop(nint dialoguePtr, ILogger logger, string? language = null)
    {
        if (_isInjecting || dialoguePtr == 0)
        {
            return false;
        }

        string buttonLabel = CerebrumStrings.Get(language, "MenuButtonLabel");

        if (_pcButtonAttached && _pcButtonPtr != 0 && _pcButtonDialoguePtr == dialoguePtr)
        {
            ConfigureButtonText(new UObject(_pcButtonPtr), buttonLabel, logger);
            if (_isInputMenuOpen)
            {
                SetWidgetVisible(_pcButtonPtr, false);
                RefreshInputMenuLabels(language, logger);
            }
            else if (_isSubmenuOpen)
            {
                SetWidgetVisible(_pcButtonPtr, false);
                RefreshSubmenuLabels(language, logger);
            }
            else
            {
                SetWidgetVisible(_pcButtonPtr, true);
                UpdateCanvasButtonPosition(new UObject(dialoguePtr), buttonLabel, logger);
            }

            return true;
        }

        _isInjecting = true;
        try
        {
            var dialogue = new UObject(dialoguePtr);
            if (!dialogue.IsValid)
            {
                return false;
            }

            if (_pcButtonPtr == 0 || _pcButtonDialoguePtr != dialoguePtr)
            {
                nint created = CreateReplyWidget(dialoguePtr, logger);
                if (created == 0)
                {
                    return false;
                }

                _pcButtonPtr = created;
                _pcButtonSlotPtr = 0;
                _pcButtonDialoguePtr = dialoguePtr;
                _pcButtonAttached = false;
                ConfigureButtonText(new UObject(created), buttonLabel, logger);
            }

            if (TryAttachAboveResponseBoxInCanvas(dialogue, _pcButtonPtr, buttonLabel, logger))
            {
                ConfigureButtonText(new UObject(_pcButtonPtr), buttonLabel, logger);
                _pcButtonAttached = true;
                _attachedInCanvas = true;
                if (_isSubmenuOpen)
                {
                    SetWidgetVisible(_pcButtonPtr, false);
                }

                return true;
            }

            // Safe fallback: append to the END of PlayerResponseVerticalBox so vanilla indices 0..N-1 never shift.
            UObject? vbox = dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseVerticalBox);
            if (vbox != null && vbox.IsValid && !IsChildInPanel(vbox, _pcButtonPtr, logger))
            {
                if (AddChildToVerticalBox(vbox, _pcButtonPtr, logger))
                {
                    ConfigureButtonText(new UObject(_pcButtonPtr), buttonLabel, logger);
                    _pcButtonAttached = true;
                    _attachedInCanvas = false;
                    if (_isSubmenuOpen)
                    {
                        SetWidgetVisible(_pcButtonPtr, false);
                    }

                    logger.Info(
                        $"[Cerebrum] Attached '{buttonLabel}' (0x{_pcButtonPtr:X}) at END of PlayerResponseVerticalBox " +
                        $"(0x{vbox.Address:X}) via fallback (vanilla indices preserved).");
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            logger.Warn($"[Cerebrum] EnsurePcDialogueButtonAtTop failed: {ex.Message}");
            return false;
        }
        finally
        {
            _isInjecting = false;
        }
    }

    public bool OpenSubmenu(nint dialoguePtr, ILogger logger, string? language = null, bool includeDevMode = false)
    {
        if (dialoguePtr == 0)
        {
            return false;
        }

        if (_pcButtonPtr == 0 || _pcButtonDialoguePtr != dialoguePtr)
        {
            if (!EnsurePcDialogueButtonAtTop(dialoguePtr, logger, language))
            {
                return false;
            }
        }

        if (_isInjecting)
        {
            return false;
        }

        _isInjecting = true;
        try
        {
            var dialogue = new UObject(dialoguePtr);
            if (!dialogue.IsValid)
            {
                return false;
            }

            string dialogLabel = CerebrumStrings.Get(language, "DialogButtonLabel");
            string devLabel = CerebrumStrings.Get(language, "DevDialogButtonLabel");
            string backLabel = CerebrumStrings.Get(language, "BackButtonLabel");

            if (!EnsureSubmenuWidget(dialoguePtr, ref _dialogOptionButtonPtr, dialogLabel, logger) ||
                (includeDevMode && !EnsureSubmenuWidget(dialoguePtr, ref _devOptionButtonPtr, devLabel, logger)) ||
                !EnsureSubmenuWidget(dialoguePtr, ref _backOptionButtonPtr, backLabel, logger))
            {
                return false;
            }

            if (_targetCanvasPtr != 0 && _hasCachedBoxPos)
            {
                var targetCanvas = new UObject(_targetCanvasPtr);
                if (targetCanvas.IsValid)
                {
                    float submenuBottomY = _cachedBoxPosY - ButtonBaseOffset;
                    float dialogY = includeDevMode ? submenuBottomY - (2 * SubmenuRowPitch) : submenuBottomY - SubmenuRowPitch;
                    AttachOrPositionSubmenuCanvasButton(
                        targetCanvas,
                        _dialogOptionButtonPtr,
                        ref _dialogOptionSlotPtr,
                        new UeVector2D(_cachedBoxPosX, dialogY),
                        logger);
                    if (includeDevMode && _devOptionButtonPtr != 0)
                    {
                        AttachOrPositionSubmenuCanvasButton(
                            targetCanvas,
                            _devOptionButtonPtr,
                            ref _devOptionSlotPtr,
                            new UeVector2D(_cachedBoxPosX, submenuBottomY - SubmenuRowPitch),
                            logger);
                    }
                    AttachOrPositionSubmenuCanvasButton(
                        targetCanvas,
                        _backOptionButtonPtr,
                        ref _backOptionSlotPtr,
                        new UeVector2D(_cachedBoxPosX, submenuBottomY),
                        logger);
                    _attachedInCanvas = true;
                }
            }
            else
            {
                UObject? vbox = dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseVerticalBox);
                if (vbox == null || !vbox.IsValid)
                {
                    return false;
                }

                AttachToPanelIfMissing(vbox, _dialogOptionButtonPtr, logger);
                if (includeDevMode && _devOptionButtonPtr != 0)
                {
                    AttachToPanelIfMissing(vbox, _devOptionButtonPtr, logger);
                }
                AttachToPanelIfMissing(vbox, _backOptionButtonPtr, logger);
                _attachedInCanvas = false;
            }

            SetWidgetVisible(_pcButtonPtr, false);
            SetWidgetVisible(_inputPromptButtonPtr, false);
            SetVanillaResponseAreaVisible(dialogue, false, logger);
            SetWidgetVisible(_dialogOptionButtonPtr, true);
            if (_devOptionButtonPtr != 0)
            {
                SetWidgetVisible(_devOptionButtonPtr, includeDevMode);
            }
            SetWidgetVisible(_backOptionButtonPtr, true);
            _isInputMenuOpen = false;
            _isSubmenuOpen = true;
            ClearInjectedHover();
            RefreshSubmenuLabels(language, logger);
            return true;
        }
        catch (Exception ex)
        {
            logger.Warn($"[Cerebrum] OpenSubmenu failed: {ex.Message}");
            return false;
        }
        finally
        {
            _isInjecting = false;
        }
    }

    public bool OpenInputMenu(nint dialoguePtr, ILogger logger, string? language = null)
    {
        if (dialoguePtr == 0)
        {
            return false;
        }

        if (_pcButtonPtr == 0 || _pcButtonDialoguePtr != dialoguePtr)
        {
            if (!EnsurePcDialogueButtonAtTop(dialoguePtr, logger, language))
            {
                return false;
            }
        }

        if (_isInjecting)
        {
            return false;
        }

        _isInjecting = true;
        try
        {
            var dialogue = new UObject(dialoguePtr);
            if (!dialogue.IsValid)
            {
                return false;
            }

            string promptLabel = CerebrumStrings.Get(language, "InputPromptPlaceholderButton");
            string backLabel = CerebrumStrings.Get(language, "BackButtonLabel");

            if (!EnsureSubmenuWidget(dialoguePtr, ref _inputPromptButtonPtr, promptLabel, logger) ||
                !EnsureSubmenuWidget(dialoguePtr, ref _backOptionButtonPtr, backLabel, logger))
            {
                return false;
            }

            if (_targetCanvasPtr != 0 && _hasCachedBoxPos)
            {
                var targetCanvas = new UObject(_targetCanvasPtr);
                if (targetCanvas.IsValid)
                {
                    float submenuBottomY = _cachedBoxPosY - ButtonBaseOffset;
                    AttachOrPositionSubmenuCanvasButton(
                        targetCanvas,
                        _inputPromptButtonPtr,
                        ref _inputPromptSlotPtr,
                        new UeVector2D(_cachedBoxPosX, submenuBottomY - SubmenuRowPitch),
                        logger);
                    AttachOrPositionSubmenuCanvasButton(
                        targetCanvas,
                        _backOptionButtonPtr,
                        ref _backOptionSlotPtr,
                        new UeVector2D(_cachedBoxPosX, submenuBottomY),
                        logger);
                    _attachedInCanvas = true;
                }
            }
            else
            {
                UObject? vbox = dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseVerticalBox);
                if (vbox == null || !vbox.IsValid)
                {
                    return false;
                }

                AttachToPanelIfMissing(vbox, _inputPromptButtonPtr, logger);
                AttachToPanelIfMissing(vbox, _backOptionButtonPtr, logger);
                _attachedInCanvas = false;
            }

            SetWidgetVisible(_pcButtonPtr, false);
            SetWidgetVisible(_dialogOptionButtonPtr, false);
            SetWidgetVisible(_devOptionButtonPtr, false);
            SetVanillaResponseAreaVisible(dialogue, false, logger);
            SetWidgetVisible(_inputPromptButtonPtr, true);
            SetWidgetVisible(_backOptionButtonPtr, true);
            _isSubmenuOpen = false;
            _isInputMenuOpen = true;
            ClearInjectedHover();
            RefreshInputMenuLabels(language, logger);
            return true;
        }
        catch (Exception ex)
        {
            logger.Warn($"[Cerebrum] OpenInputMenu failed: {ex.Message}");
            return false;
        }
        finally
        {
            _isInjecting = false;
        }
    }

    public bool HasMerchantVanillaReply(nint dialoguePtr)
    {
        if (dialoguePtr == 0)
        {
            return false;
        }

        try
        {
            var dialogue = new UObject(dialoguePtr);
            if (!dialogue.IsValid)
            {
                return false;
            }

            UObject? vbox = dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseVerticalBox);
            if (vbox == null || !vbox.IsValid)
            {
                return false;
            }

            int count = GetChildrenCount(vbox, logger: null);
            for (int i = 0; i < count; i++)
            {
                nint childPtr = GetChildAt(vbox, i, logger: null);
                if (childPtr == 0 || IsInjectedButton(childPtr))
                {
                    continue;
                }

                string? text = TryReadChildText(new UObject(childPtr), UeCompatibility.PropTextBlock);
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                if (text.Contains("товар", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("торгов", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("wares", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("trade", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("shop", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore transient UI inspection errors.
        }

        return false;
    }

    public void CloseSubmenu(nint dialoguePtr, ILogger logger, string? language = null)
    {
        _isSubmenuOpen = false;
        _isInputMenuOpen = false;
        SetWidgetVisible(_dialogOptionButtonPtr, false);
        SetWidgetVisible(_devOptionButtonPtr, false);
        SetWidgetVisible(_backOptionButtonPtr, false);
        SetWidgetVisible(_inputPromptButtonPtr, false);

        if (dialoguePtr == 0)
        {
            return;
        }

        var dialogue = new UObject(dialoguePtr);
        if (!dialogue.IsValid)
        {
            return;
        }

        SetVanillaResponseAreaVisible(dialogue, true, logger);
        SetWidgetVisible(_pcButtonPtr, true);

        string menuLabel = CerebrumStrings.Get(language, "MenuButtonLabel");
        if (_pcButtonPtr != 0)
        {
            ConfigureButtonText(new UObject(_pcButtonPtr), menuLabel, logger);
        }

        UpdateCanvasButtonPosition(dialogue, menuLabel, logger);
    }

    private void RefreshSubmenuLabels(string? language, ILogger logger)
    {
        if (_dialogOptionButtonPtr != 0)
        {
            ConfigureButtonText(new UObject(_dialogOptionButtonPtr), CerebrumStrings.Get(language, "DialogButtonLabel"), logger);
            SetWidgetVisible(_dialogOptionButtonPtr, true);
        }

        if (_devOptionButtonPtr != 0)
        {
            ConfigureButtonText(new UObject(_devOptionButtonPtr), CerebrumStrings.Get(language, "DevDialogButtonLabel"), logger);
            SetWidgetVisible(_devOptionButtonPtr, true);
        }

        if (_backOptionButtonPtr != 0)
        {
            ConfigureButtonText(new UObject(_backOptionButtonPtr), CerebrumStrings.Get(language, "BackButtonLabel"), logger);
            SetWidgetVisible(_backOptionButtonPtr, true);
        }
    }

    private void RefreshInputMenuLabels(string? language, ILogger logger)
    {
        if (_inputPromptButtonPtr != 0)
        {
            ConfigureButtonText(new UObject(_inputPromptButtonPtr), CerebrumStrings.Get(language, "InputPromptPlaceholderButton"), logger);
            SetWidgetVisible(_inputPromptButtonPtr, true);
        }

        if (_backOptionButtonPtr != 0)
        {
            ConfigureButtonText(new UObject(_backOptionButtonPtr), CerebrumStrings.Get(language, "BackButtonLabel"), logger);
            SetWidgetVisible(_backOptionButtonPtr, true);
        }
    }

    private bool EnsureSubmenuWidget(nint dialoguePtr, ref nint buttonPtr, string label, ILogger logger)
    {
        if (buttonPtr == 0 || !new UObject(buttonPtr).IsValid)
        {
            buttonPtr = CreateReplyWidget(dialoguePtr, logger);
            if (buttonPtr == 0)
            {
                return false;
            }
        }

        ConfigureButtonText(new UObject(buttonPtr), label, logger);
        return true;
    }

    private static void AttachToPanelIfMissing(UObject vbox, nint childPtr, ILogger logger)
    {
        if (childPtr != 0 && !IsChildInPanel(vbox, childPtr, logger))
        {
            AddChildToVerticalBox(vbox, childPtr, logger);
        }
    }

    private void AttachOrPositionSubmenuCanvasButton(
        UObject targetCanvas,
        nint buttonPtr,
        ref nint slotPtr,
        UeVector2D pos,
        ILogger logger)
    {
        if (buttonPtr == 0)
        {
            return;
        }

        if (slotPtr == 0 || !new UObject(slotPtr).IsValid)
        {
            UObject? newSlot = AttachWidgetToCanvas(
                targetCanvas,
                buttonPtr,
                _cachedBoxAnchors,
                _cachedBoxAlign,
                pos,
                _cachedBoxSize,
                zOrder: 12,
                logger);
            if (newSlot != null && newSlot.IsValid)
            {
                slotPtr = newSlot.Address;
            }
        }
        else
        {
            var existingSlot = new UObject(slotPtr);
            InvokeSetter(existingSlot, "SetPosition", "InPosition", pos);
        }
    }

    private void SetVanillaResponseAreaVisible(UObject dialogue, bool visible, ILogger logger)
    {
        if (_attachedInCanvas)
        {
            UObject? responseBox = dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseBox)
                ?? dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseVerticalBox);
            if (responseBox != null && responseBox.IsValid)
            {
                SetWidgetVisible(responseBox.Address, visible);
            }

            return;
        }

        UObject? vbox = dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseVerticalBox);
        if (vbox == null || !vbox.IsValid)
        {
            return;
        }

        int count = GetChildrenCount(vbox, logger);
        for (int i = 0; i < count; i++)
        {
            nint childPtr = GetChildAt(vbox, i, logger);
            if (childPtr != 0 && !IsInjectedButton(childPtr))
            {
                SetWidgetVisible(childPtr, visible);
            }
        }
    }

    private static void SetWidgetVisible(nint widgetPtr, bool visible)
    {
        if (widgetPtr == 0)
        {
            return;
        }

        var widget = new UObject(widgetPtr);
        if (widget.IsValid)
        {
            InvokeSetter<byte>(widget, "SetVisibility", "InVisibility", visible ? SlateVisible : SlateCollapsed);
        }
    }

    private bool TryAttachAboveResponseBoxInCanvas(UObject dialogue, nint buttonPtr, string buttonLabel, ILogger logger)
    {
        UObject? responseBox = dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseBox)
            ?? dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseVerticalBox);

        UObject? targetCanvas = null;
        UObject? canvasChild = null;

        // Walk up from PlayerResponseBox to find the enclosing CanvasPanel.
        UObject? cursor = responseBox;
        for (int depth = 0; depth < 8 && cursor != null && cursor.IsValid; depth++)
        {
            UObject? parent = InvokeGetObject(cursor, "GetParent");
            if (parent == null || !parent.IsValid)
            {
                break;
            }

            if (parent.GetClass()?.FindFunction("AddChildToCanvas") != null)
            {
                targetCanvas = parent;
                canvasChild = cursor;
                break;
            }

            cursor = parent;
        }

        if (targetCanvas == null)
        {
            UObject? directCanvas = dialogue.GetObjectProperty("CanvasPanel_0");
            if (directCanvas != null && directCanvas.IsValid &&
                directCanvas.GetClass()?.FindFunction("AddChildToCanvas") != null)
            {
                targetCanvas = directCanvas;
                canvasChild = responseBox;
            }
        }

        if (targetCanvas == null || !targetCanvas.IsValid)
        {
            logger.Warn("[Cerebrum] Could not find enclosing CanvasPanel for PlayerResponseBox; will use fallback.");
            return false;
        }

        _targetCanvasPtr = targetCanvas.Address;

        UeAnchors anchors = new()
        {
            Minimum = new UeVector2D(0.0f, 1.0f),
            Maximum = new UeVector2D(0.0f, 1.0f)
        };
        UeVector2D align = new(0.0f, 1.0f);
        UeVector2D pos = new(120.0f, -380.0f);
        UeVector2D size = new(DefaultButtonWidth, ButtonHeight);

        UObject? refSlot = canvasChild?.GetObjectProperty("Slot");
        if (refSlot != null && refSlot.IsValid)
        {
            bool gotAnchors = InvokeGetter(refSlot, "GetAnchors", out UeAnchors boxAnchors);
            bool gotAlign = InvokeGetter(refSlot, "GetAlignment", out UeVector2D boxAlign);
            bool gotPos = InvokeGetter(refSlot, "GetPosition", out UeVector2D boxPos);
            bool gotSize = InvokeGetter(refSlot, "GetSize", out UeVector2D boxSize);

            logger.Info(
                $"[Cerebrum] PlayerResponseBox slot (widget='{canvasChild?.GetName()}', slot=0x{refSlot.Address:X}, canvas='{targetCanvas.GetName()}'): " +
                $"anchors=({boxAnchors.Minimum.X:F2},{boxAnchors.Minimum.Y:F2})-({boxAnchors.Maximum.X:F2},{boxAnchors.Maximum.Y:F2}) [ok={gotAnchors}], " +
                $"align=({boxAlign.X:F2},{boxAlign.Y:F2}) [ok={gotAlign}], " +
                $"pos=({boxPos.X:F1},{boxPos.Y:F1}) [ok={gotPos}], " +
                $"size=({boxSize.X:F1},{boxSize.Y:F1}) [ok={gotSize}].");

            if (gotAnchors)
            {
                anchors = boxAnchors;
                // If vertically stretched, pin to the top anchor so Position.Y shifts cleanly above the box.
                if (Math.Abs(anchors.Minimum.Y - anchors.Maximum.Y) > 0.001f)
                {
                    anchors.Maximum.Y = anchors.Minimum.Y;
                }
            }

            if (gotAlign)
            {
                align = boxAlign;
            }

            if (gotPos)
            {
                _cachedBoxPosX = boxPos.X;
                _cachedBoxPosY = boxPos.Y;
                _hasCachedBoxPos = true;

                int responseHeight = EstimateVanillaResponseHeight(dialogue, logger);
                _lastPositionedHeight = responseHeight;
                float targetY = boxPos.Y - ButtonBaseOffset - responseHeight;
                pos = new UeVector2D(boxPos.X, targetY);
            }

            if (gotSize && boxSize.X > 80.0f)
            {
                size = new UeVector2D(Math.Min(boxSize.X, MaxButtonWidth), ButtonHeight);
            }
        }

        _cachedBoxAnchors = anchors;
        _cachedBoxAlign = align;
        _cachedBoxSize = size;

        UObject? newSlot = AttachWidgetToCanvas(targetCanvas, buttonPtr, anchors, align, pos, size, zOrder: 10, logger);
        if (newSlot == null || !newSlot.IsValid)
        {
            return false;
        }

        _pcButtonSlotPtr = newSlot.Address;

        logger.Info(
            $"[Cerebrum] Anchored '{buttonLabel}' (0x{buttonPtr:X}) in CanvasPanel '{targetCanvas.GetName()}' (0x{targetCanvas.Address:X}) " +
            $"above '{canvasChild?.GetName() ?? "<none>"}' (estHeight={_lastPositionedHeight}): " +
            $"anchors=({anchors.Minimum.X:F2},{anchors.Minimum.Y:F2})-({anchors.Maximum.X:F2},{anchors.Maximum.Y:F2}), " +
            $"align=({align.X:F2},{align.Y:F2}), pos=({pos.X:F1},{pos.Y:F1}), size=({size.X:F1},{size.Y:F1}).");
        return true;
    }

    private static UObject? AttachWidgetToCanvas(
        UObject targetCanvas,
        nint buttonPtr,
        UeAnchors anchors,
        UeVector2D align,
        UeVector2D pos,
        UeVector2D size,
        int zOrder,
        ILogger logger)
    {
        UObject? newSlot = targetCanvas.AddChild(new UObject(buttonPtr))
            ?? AddChildToCanvasViaProcessEvent(targetCanvas, buttonPtr, logger);
        if (newSlot == null || !newSlot.IsValid)
        {
            logger.Warn($"[Cerebrum] AddChild/AddChildToCanvas returned null on '{targetCanvas.GetName()}' (0x{targetCanvas.Address:X}).");
            return null;
        }

        InvokeSetter(newSlot, "SetAnchors", "InAnchors", anchors);
        InvokeSetter(newSlot, "SetAlignment", "InAlignment", align);
        InvokeSetter(newSlot, "SetPosition", "InPosition", pos);
        InvokeSetter<byte>(newSlot, "SetAutoSize", "InbAutoSize", 0);
        InvokeSetter(newSlot, "SetSize", "InSize", size);
        InvokeSetter(newSlot, "SetZOrder", "InZOrder", zOrder);
        return newSlot;
    }

    private void UpdateCanvasButtonPosition(UObject dialogue, string buttonLabel, ILogger logger)
    {
        if (!_hasCachedBoxPos || _pcButtonSlotPtr == 0 || !dialogue.IsValid)
        {
            return;
        }

        int responseHeight = EstimateVanillaResponseHeight(dialogue, logger);
        if (responseHeight == _lastPositionedHeight)
        {
            return;
        }

        _lastPositionedHeight = responseHeight;
        float targetY = _cachedBoxPosY - ButtonBaseOffset - responseHeight;
        var slot = new UObject(_pcButtonSlotPtr);
        if (slot.IsValid)
        {
            InvokeSetter(slot, "SetPosition", "InPosition", new UeVector2D(_cachedBoxPosX, targetY));
            logger.Info(
                $"[Cerebrum] Repositioned '{buttonLabel}' for estHeight={responseHeight}: pos=({_cachedBoxPosX:F1},{targetY:F1}).");
        }
    }

    private int EstimateVanillaResponseHeight(UObject dialogue, ILogger logger)
    {
        UObject? vbox = dialogue.GetObjectProperty(UeCompatibility.PropPlayerResponseVerticalBox);
        if (vbox == null || !vbox.IsValid)
        {
            return (int)ButtonPerReplyHeight;
        }

        int totalChildren = GetChildrenCount(vbox, logger);
        float totalHeight = 0.0f;
        int vanillaItems = 0;

        for (int i = 0; i < totalChildren; i++)
        {
            nint childPtr = GetChildAt(vbox, i, logger);
            if (childPtr == 0 || IsInjectedButton(childPtr))
            {
                continue;
            }

            vanillaItems++;
            var childObj = new UObject(childPtr);
            string? text = childObj.IsValid ? TryReadChildText(childObj, UeCompatibility.PropTextBlock) : null;
            int lineCount = EstimateTextLineCount(text);
            totalHeight += ButtonPerReplyHeight + ((lineCount - 1) * WrappedLineExtraHeight);
        }

        if (vanillaItems == 0)
        {
            return (int)ButtonPerReplyHeight;
        }

        return Math.Max((int)ButtonPerReplyHeight, (int)Math.Ceiling(totalHeight));
    }

    private static int EstimateTextLineCount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 1;
        }

        int lines = 0;
        foreach (string segment in text.Split('\n'))
        {
            string trimmed = segment.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            lines += Math.Max(1, (int)Math.Ceiling(trimmed.Length / (double)EstimatedCharsPerLine));
        }

        return Math.Max(1, lines);
    }

    private static unsafe nint CreateReplyWidget(nint worldContextPtr, ILogger logger)
    {
        UClass? replyCls = UClass.Find("UI_Reply_C");
        if (replyCls == null || !replyCls.IsValid)
        {
            logger.Warn("[Cerebrum] UI_Reply_C class not found.");
            return 0;
        }

        // Prefer Longhouse v0.2.0 native UObject.CreateWidget API.
        UObject? created = UObject.CreateWidget(new UObject(worldContextPtr), replyCls);
        if (created != null && created.IsValid)
        {
            logger.Info($"[Cerebrum] Created UI_Reply_C instance via UObject.CreateWidget at 0x{created.Address:X}.");
            return created.Address;
        }

        // Fallback via WidgetBlueprintLibrary::Create ProcessEvent.
        UClass? wblCls = UClass.Find("WidgetBlueprintLibrary");
        if (wblCls == null || !wblCls.IsValid)
        {
            logger.Warn("[Cerebrum] WidgetBlueprintLibrary class not found.");
            return 0;
        }

        UObject? wblCdo = FindDefaultWidgetBlueprintLibrary();
        if (wblCdo == null || !wblCdo.IsValid)
        {
            logger.Warn("[Cerebrum] Default__WidgetBlueprintLibrary CDO not found.");
            return 0;
        }

        UFunction? fnCreate = wblCls.FindFunction("Create");
        if (fnCreate == null || !fnCreate.IsValid)
        {
            logger.Warn("[Cerebrum] WidgetBlueprintLibrary::Create UFunction not found.");
            return 0;
        }

        var fnStruct = new UClass(fnCreate.Address);
        if (!fnStruct.TryGetPropertyOffset("WorldContextObject", out int offWorldCtx, out _) ||
            !fnStruct.TryGetPropertyOffset("WidgetType", out int offWidgetType, out _) ||
            !fnStruct.TryGetPropertyOffset("ReturnValue", out int offReturn, out _))
        {
            logger.Warn("[Cerebrum] Could not resolve parameter offsets for WidgetBlueprintLibrary::Create.");
            return 0;
        }

        bool hasOwningPlayer = fnStruct.TryGetPropertyOffset("OwningPlayer", out int offOwningPlayer, out _);

        const int bufSize = 128;
        int maxRequired = Math.Max(Math.Max(offWorldCtx, offWidgetType), offReturn) + IntPtr.Size;
        if (hasOwningPlayer)
        {
            maxRequired = Math.Max(maxRequired, offOwningPlayer + IntPtr.Size);
        }

        if (maxRequired > bufSize)
        {
            logger.Warn($"[Cerebrum] WidgetBlueprintLibrary::Create params size {maxRequired} exceeds buffer {bufSize}.");
            return 0;
        }

        byte* buf = stackalloc byte[bufSize];
        new Span<byte>(buf, bufSize).Clear();

        *(nint*)(buf + offWorldCtx) = worldContextPtr;
        *(nint*)(buf + offWidgetType) = replyCls.Address;
        if (hasOwningPlayer)
        {
            *(nint*)(buf + offOwningPlayer) = 0;
        }

        wblCdo.ProcessEvent(fnCreate, (nint)buf);
        nint createdPtr = *(nint*)(buf + offReturn);

        if (createdPtr == 0)
        {
            logger.Warn("[Cerebrum] WidgetBlueprintLibrary::Create returned null for UI_Reply_C.");
        }
        else
        {
            logger.Info($"[Cerebrum] Created UI_Reply_C instance at 0x{createdPtr:X}.");
        }

        return createdPtr;
    }

    private void ConfigureButtonText(UObject button, string buttonLabel, ILogger logger)
    {
        if (!button.IsValid)
        {
            return;
        }

        // Verified from live UI_Reply_C dump: Number='1', TextBlock='<reply>', TextBlock_122='.', T_Coins='0'.
        TrySetChildText(button, UeCompatibility.PropNumber, string.Empty);
        SetChildVisible(button, UeCompatibility.PropNumber, SlateCollapsed);
        TrySetChildText(button, UeCompatibility.PropTextBlock, buttonLabel);
        TrySetChildText(button, UeCompatibility.PropTextBlock122, string.Empty);
        SetChildVisible(button, UeCompatibility.PropTextBlock122, SlateCollapsed);
        TrySetChildText(button, UeCompatibility.PropTCoins, string.Empty);
        TrySetChildText(button, UeCompatibility.PropTCoinsStart, string.Empty);
        TrySetChildText(button, UeCompatibility.PropTCoinsEnd, string.Empty);

        ApplyButtonHoverVisual(button.Address, button.Address == _hoveredInjectedButtonPtr);
        logger.Debug($"[Cerebrum] Configured '{buttonLabel}' text on UI_Reply_C (0x{button.Address:X}).");
    }

    private static void ApplyButtonHoverVisual(nint buttonPtr, bool hovered)
    {
        if (buttonPtr == 0)
        {
            return;
        }

        var button = new UObject(buttonPtr);
        if (!button.IsValid)
        {
            return;
        }

        byte decorVisibility = hovered ? SlateHitTestInvisible : SlateHidden;
        SetChildVisible(button, UeCompatibility.PropSelectedReplyBackgroundSmall, decorVisibility);
        SetChildVisible(button, UeCompatibility.PropSelectionIcon, decorVisibility);

        UObject? textBlock = button.GetObjectProperty(UeCompatibility.PropTextBlock);
        if (textBlock != null && textBlock.IsValid)
        {
            var textColor = hovered
                ? new UeLinearColor(1.0f, 1.0f, 1.0f, 1.0f)
                : new UeLinearColor(0.75f, 0.71f, 0.65f, 1.0f);
            InvokeSetSlateColor(textBlock, "SetColorAndOpacity", "InColorAndOpacity", textColor);
        }
    }

    private static void SetChildVisible(UObject parent, string propName, byte visibility)
    {
        try
        {
            UObject? child = parent.GetObjectProperty(propName);
            if (child != null && child.IsValid)
            {
                InvokeSetter<byte>(child, "SetVisibility", "InVisibility", visibility);
            }
        }
        catch
        {
            // Ignore missing child widget on unsupported widget variants.
        }
    }

    private static unsafe bool InvokeSetSlateColor(UObject target, string funcName, string paramName, UeLinearColor color)
    {
        UFunction? fn = target.GetClass()?.FindFunction(funcName);
        if (fn == null || !fn.IsValid)
        {
            return false;
        }

        var fnStruct = new UClass(fn.Address);
        if (!fnStruct.TryGetPropertyOffset(paramName, out int offParam, out int propSize) ||
            propSize < Marshal.SizeOf<UeLinearColor>() ||
            offParam + propSize > 128)
        {
            return false;
        }

        byte* buf = stackalloc byte[128];
        new Span<byte>(buf, 128).Clear();
        *(UeLinearColor*)(buf + offParam) = color;
        target.ProcessEvent(fn, (nint)buf);
        return true;
    }

    private static UObject? FindDefaultWidgetBlueprintLibrary()
    {
        if (_cachedWblCdoPtr != 0)
        {
            var cached = new UObject(_cachedWblCdoPtr);
            if (cached.IsValid)
            {
                return cached;
            }

            _cachedWblCdoPtr = 0;
        }

        UObject? direct =
            UObject.Find("WidgetBlueprintLibrary /Script/UMG.Default__WidgetBlueprintLibrary") ??
            UObject.Find("/Script/UMG.Default__WidgetBlueprintLibrary");

        if (direct != null && direct.IsValid)
        {
            _cachedWblCdoPtr = direct.Address;
            return direct;
        }

        int total = UObject.TotalObjectCount;
        for (int i = 0; i < total; i++)
        {
            UObject? obj = UObject.GetByIndex(i);
            if (obj != null && obj.IsValid &&
                string.Equals(obj.GetName(), "Default__WidgetBlueprintLibrary", StringComparison.Ordinal))
            {
                _cachedWblCdoPtr = obj.Address;
                return obj;
            }
        }

        return null;
    }

    private static unsafe UObject? InvokeGetObject(UObject target, string funcName)
    {
        UFunction? fn = target.GetClass()?.FindFunction(funcName);
        if (fn == null || !fn.IsValid)
        {
            return null;
        }

        var fnStruct = new UClass(fn.Address);
        if (!fnStruct.TryGetPropertyOffset("ReturnValue", out int offReturn, out _) || offReturn + IntPtr.Size > 64)
        {
            return null;
        }

        byte* buf = stackalloc byte[64];
        new Span<byte>(buf, 64).Clear();
        target.ProcessEvent(fn, (nint)buf);
        nint ptr = *(nint*)(buf + offReturn);
        return ptr != 0 ? new UObject(ptr) : null;
    }

    private static unsafe bool InvokeGetter<T>(UObject target, string funcName, out T value) where T : unmanaged
    {
        value = default;
        UFunction? fn = target.GetClass()?.FindFunction(funcName);
        if (fn == null || !fn.IsValid)
        {
            return false;
        }

        var fnStruct = new UClass(fn.Address);
        if (!fnStruct.TryGetPropertyOffset("ReturnValue", out int offReturn, out _) || offReturn + sizeof(T) > 128)
        {
            return false;
        }

        byte* buf = stackalloc byte[128];
        new Span<byte>(buf, 128).Clear();
        target.ProcessEvent(fn, (nint)buf);
        value = *(T*)(buf + offReturn);
        return true;
    }

    private static unsafe bool InvokeSetter<T>(UObject target, string funcName, string paramName, T value) where T : unmanaged
    {
        UFunction? fn = target.GetClass()?.FindFunction(funcName);
        if (fn == null || !fn.IsValid)
        {
            return false;
        }

        var fnStruct = new UClass(fn.Address);
        if (!fnStruct.TryGetPropertyOffset(paramName, out int offParam, out _) || offParam + sizeof(T) > 128)
        {
            return false;
        }

        byte* buf = stackalloc byte[128];
        new Span<byte>(buf, 128).Clear();
        *(T*)(buf + offParam) = value;
        target.ProcessEvent(fn, (nint)buf);
        return true;
    }

    private static unsafe UObject? AddChildToCanvasViaProcessEvent(UObject canvas, nint childPtr, ILogger logger)
    {
        UFunction? fn = canvas.GetClass()?.FindFunction("AddChildToCanvas");
        if (fn == null || !fn.IsValid)
        {
            return null;
        }

        var fnStruct = new UClass(fn.Address);
        if (!fnStruct.TryGetPropertyOffset("Content", out int offContent, out _) ||
            !fnStruct.TryGetPropertyOffset("ReturnValue", out int offReturn, out _))
        {
            logger.Warn("[Cerebrum] Could not resolve parameter offsets for AddChildToCanvas.");
            return null;
        }

        if (Math.Max(offContent, offReturn) + IntPtr.Size > 64)
        {
            return null;
        }

        byte* buf = stackalloc byte[64];
        new Span<byte>(buf, 64).Clear();
        *(nint*)(buf + offContent) = childPtr;
        canvas.ProcessEvent(fn, (nint)buf);
        nint slotPtr = *(nint*)(buf + offReturn);
        return slotPtr != 0 ? new UObject(slotPtr) : null;
    }

    private static unsafe bool IsChildInPanel(UObject panel, nint childPtr, ILogger logger)
    {
        int count = GetChildrenCount(panel, logger);
        for (int i = 0; i < count; i++)
        {
            if (GetChildAt(panel, i, logger) == childPtr)
            {
                return true;
            }
        }

        return false;
    }

    private static unsafe int GetChildrenCount(UObject panel, ILogger? logger)
    {
        UFunction? fn = panel.GetClass()?.FindFunction("GetChildrenCount");
        if (fn == null || !fn.IsValid)
        {
            return 0;
        }

        var fnStruct = new UClass(fn.Address);
        if (!fnStruct.TryGetPropertyOffset("ReturnValue", out int offReturn, out _) || offReturn + sizeof(int) > 64)
        {
            logger?.Warn("[Cerebrum] Could not resolve ReturnValue offset for GetChildrenCount.");
            return 0;
        }

        byte* buf = stackalloc byte[64];
        new Span<byte>(buf, 64).Clear();
        panel.ProcessEvent(fn, (nint)buf);
        return *(int*)(buf + offReturn);
    }

    private static unsafe nint GetChildAt(UObject panel, int index, ILogger? logger)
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
            logger?.Warn("[Cerebrum] Could not resolve parameter offsets for GetChildAt.");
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

    private static unsafe bool AddChildToVerticalBox(UObject panel, nint childPtr, ILogger logger)
    {
        if (childPtr == 0)
        {
            return false;
        }

        UClass? panelCls = panel.GetClass();
        UFunction? fn = panelCls?.FindFunction("AddChildToVerticalBox") ?? panelCls?.FindFunction("AddChild");
        if (fn == null || !fn.IsValid)
        {
            logger.Warn("[Cerebrum] AddChildToVerticalBox / AddChild UFunction not found on PlayerResponseVerticalBox.");
            return false;
        }

        var fnStruct = new UClass(fn.Address);
        if (!fnStruct.TryGetPropertyOffset("Content", out int offContent, out _) || offContent + IntPtr.Size > 64)
        {
            logger.Warn("[Cerebrum] Could not resolve Content offset for AddChildToVerticalBox.");
            return false;
        }

        byte* buf = stackalloc byte[64];
        new Span<byte>(buf, 64).Clear();
        *(nint*)(buf + offContent) = childPtr;
        panel.ProcessEvent(fn, (nint)buf);
        return true;
    }

    private static string? TryReadChildText(UObject parent, string propName)
    {
        try
        {
            UObject? child = parent.GetObjectProperty(propName);
            return child != null && child.IsValid ? child.GetWidgetText() : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TrySetChildText(UObject parent, string propName, string text)
    {
        try
        {
            UObject? child = parent.GetObjectProperty(propName);
            if (child == null || !child.IsValid)
            {
                return false;
            }

            return child.SetWidgetText(text) == LhStatus.Ok;
        }
        catch
        {
            return false;
        }
    }
}
