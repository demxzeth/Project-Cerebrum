using System.Diagnostics;
using System.Text;
using Cerebrum.Core.Localization;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Cerebrum.Mod;

/// <summary>
/// Manages free-text keyboard input (including Ctrl+V paste and sent-message history)
/// during an active <c>UI_Dialogue_C</c> session via <see cref="ITextInputService"/> and
/// <see cref="IHotkeyService"/> in <c>Longhouse.Butter</c>. Contains zero direct P/Invoke calls.
/// </summary>
public sealed class FreeTextInputController : IDisposable, ITextInputSessionHandler
{
    private const int VkTab = 0x09;
    private const int VkF4 = 0x73;
    private const int DefaultPushToTalkVk = 0x56;

    private const int MaxInputLength = 400;
    private const int MaxSentHistoryCount = 20;
    private const int StreamUpdateIntervalMs = 70;

    private readonly IGameThreadDispatcher _dispatcher;
    private readonly ILogger _logger;
    private readonly ITextInputService? _textInput;
    private readonly IHotkeyService? _hotkeys;
    private readonly object _sync = new();
    private readonly StringBuilder _inputBuffer = new();
    private readonly List<string> _sentHistory = new(MaxSentHistoryCount + 1);
    private int _historyCursor = -1;
    private string _savedUnsentDraft = string.Empty;

    private IDisposable? _captureSession;
    private volatile bool _isEnabled = true;
    private volatile bool _isInputModeActive;
    private volatile bool _isBusy;
    private volatile bool _disposed;
    private volatile int _toggleHotkeyVk = VkTab;
    private volatile bool _isPushToTalkEnabled;
    private volatile int _pushToTalkVk = DefaultPushToTalkVk;
    private volatile bool _isDevModePrefix;
    private volatile bool _isPushToTalkHeld;
    private bool _wasToggleDown;
    private bool _wasF4Down;
    private volatile string _language = "en";
    private nint _activeDialoguePtr;
    private long _lastStreamUiUpdateTicks;

    public event Action<nint, string>? MessageSubmitted;
    public event Action<nint>? PushToTalkPressed;
    public event Action<nint>? PushToTalkReleased;
    public event Action<nint, bool>? InputModeChanged;
    public event Action<nint>? NpcCardTogglePressed;

    public string Language
    {
        get => _language;
        set => _language = string.IsNullOrWhiteSpace(value) ? "en" : value.Trim();
    }

    public int ToggleHotkeyVk
    {
        get => _toggleHotkeyVk;
        set => _toggleHotkeyVk = value > 0 ? value : VkTab;
    }

    public bool IsPushToTalkEnabled
    {
        get => _isPushToTalkEnabled;
        set => _isPushToTalkEnabled = value;
    }

    public int PushToTalkVk
    {
        get => _pushToTalkVk;
        set => _pushToTalkVk = value > 0 ? value : DefaultPushToTalkVk;
    }

    public bool IsDevModePrefix
    {
        get => _isDevModePrefix;
        set => _isDevModePrefix = value;
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            _isEnabled = value;
            if (!value)
            {
                CancelInputMode(updateUi: false);
            }
        }
    }

    public bool IsInputModeActive => _isInputModeActive;

    public nint HookedHwnd => _textInput?.GetGameWindowHandle() ?? 0;

    public nint ActiveDialoguePtr
    {
        get
        {
            lock (_sync)
            {
                return _activeDialoguePtr;
            }
        }
    }

    public FreeTextInputController(
        IGameThreadDispatcher dispatcher,
        ILogger logger,
        ITextInputService? textInput = null,
        IHotkeyService? hotkeys = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _textInput = textInput;
        _hotkeys = hotkeys;
    }

    /// <summary>
    /// Polls dialogue hotkeys (Tab toggle, F4 NPC card, V push-to-talk) through shared Butter services.
    /// Kept under the existing name for compatibility with ModEntry.OnTick.
    /// </summary>
    public bool EnsureHookInstalledThrottled()
    {
        if (_disposed || !_isEnabled)
        {
            return false;
        }

        nint dlg = ActiveDialoguePtr;
        if (dlg == 0)
        {
            _wasToggleDown = false;
            _wasF4Down = false;
            if (_isPushToTalkHeld)
            {
                _isPushToTalkHeld = false;
            }

            return _textInput is not null;
        }

        // F4 NPC card toggle.
        bool f4Down = IsKeyDown(VkF4);
        if (f4Down && !_wasF4Down && !_isBusy)
        {
            NpcCardTogglePressed?.Invoke(dlg);
        }

        _wasF4Down = f4Down;

        // Tab free-text input toggle.
        bool toggleDown = IsKeyDown(_toggleHotkeyVk);
        if (toggleDown && !_wasToggleDown && !_isBusy)
        {
            if (_isInputModeActive)
            {
                CancelInputMode(updateUi: true);
            }
            else
            {
                EnterInputMode();
            }
        }

        _wasToggleDown = toggleDown;

        // Push-to-Talk (when not typing).
        if (!_isInputModeActive && _isPushToTalkEnabled && !_isBusy)
        {
            bool pttDown = IsKeyDown(_pushToTalkVk);
            if (pttDown && !_isPushToTalkHeld)
            {
                _isPushToTalkHeld = true;
                PushToTalkPressed?.Invoke(dlg);
            }
            else if (!pttDown && _isPushToTalkHeld)
            {
                _isPushToTalkHeld = false;
                PushToTalkReleased?.Invoke(dlg);
            }
        }
        else if (_isPushToTalkHeld && !IsKeyDown(_pushToTalkVk))
        {
            _isPushToTalkHeld = false;
            PushToTalkReleased?.Invoke(dlg);
        }

        return _textInput is not null;
    }

    public bool EnsureHookInstalled() => _textInput is not null;

    public void OnDialogueOpened(nint dialoguePtr)
    {
        if (_disposed)
        {
            return;
        }

        lock (_sync)
        {
            ReleaseCaptureLocked();
            _activeDialoguePtr = dialoguePtr;
            _inputBuffer.Clear();
            _historyCursor = -1;
            _savedUnsentDraft = string.Empty;
            _isInputModeActive = false;
            _isPushToTalkHeld = false;
            _isDevModePrefix = false;
            _isBusy = false;
            _lastStreamUiUpdateTicks = 0;
        }
    }

    public void OnDialogueClosed(nint dialoguePtr)
    {
        lock (_sync)
        {
            if (dialoguePtr == 0 || _activeDialoguePtr == dialoguePtr)
            {
                ReleaseCaptureLocked();
                _activeDialoguePtr = 0;
                _inputBuffer.Clear();
                _isInputModeActive = false;
                _isPushToTalkHeld = false;
                _isDevModePrefix = false;
                _isBusy = false;
            }
        }
    }

    public void SetBusy(bool isBusy)
    {
        _isBusy = isBusy;
    }

    public bool EnterInputMode() => EnterInputModeWithText(string.Empty);

    public bool EnterInputModeWithText(string initialText)
    {
        if (_disposed || !_isEnabled || _isBusy || _textInput is null)
        {
            return false;
        }

        string text = SafeTruncateUtf16(SanitizeInputText(initialText), MaxInputLength);

        nint dialoguePtr;
        lock (_sync)
        {
            dialoguePtr = _activeDialoguePtr;
            if (dialoguePtr == 0)
            {
                return false;
            }

            ReleaseCaptureLocked();
            _isInputModeActive = true;
            _inputBuffer.Clear();
            if (text.Length > 0)
            {
                _inputBuffer.Append(text);
            }

            _historyCursor = -1;
            _savedUnsentDraft = string.Empty;

            var options = new TextInputCaptureOptions(
                InitialText: text,
                MaxLength: MaxInputLength,
                AllowPaste: true,
                EndOnEnter: true,
                EndOnEscape: true,
                EndOnFocusLost: false);
            _captureSession = _textInput.BeginCapture(options, this);
        }

        _logger.Info($"[Cerebrum] EnterInputMode activated for dialogue 0x{dialoguePtr:X} (prefillLen={text.Length}, hwnd=0x{HookedHwnd:X}).");
        FlushDialogueText(dialoguePtr, FormatDraft(text), logResult: true);
        InputModeChanged?.Invoke(dialoguePtr, true);
        return true;
    }

    // ---------- ITextInputSessionHandler ----------

    public void OnTextChanged(string currentText)
    {
        nint dialoguePtr;
        string draft;
        lock (_sync)
        {
            if (!_isInputModeActive || _activeDialoguePtr == 0)
            {
                return;
            }

            string sanitized = SafeTruncateUtf16(SanitizeInputText(currentText), MaxInputLength);
            _inputBuffer.Clear();
            _inputBuffer.Append(sanitized);
            _historyCursor = -1;
            dialoguePtr = _activeDialoguePtr;
            draft = sanitized;
        }

        FlushDialogueText(dialoguePtr, FormatDraft(draft), logResult: false);
    }

    public void OnSubmitted(string finalText)
    {
        nint dialoguePtr;
        string submitted;
        lock (_sync)
        {
            dialoguePtr = _activeDialoguePtr;
            submitted = SanitizeInputText(string.IsNullOrEmpty(finalText) ? _inputBuffer.ToString() : finalText);
            _inputBuffer.Clear();
            _historyCursor = -1;
            _savedUnsentDraft = string.Empty;
            _isInputModeActive = false;
            ReleaseCaptureLocked();

            if (!string.IsNullOrWhiteSpace(submitted))
            {
                if (_sentHistory.Count == 0 || !string.Equals(_sentHistory[^1], submitted, StringComparison.Ordinal))
                {
                    _sentHistory.Add(submitted);
                    while (_sentHistory.Count > MaxSentHistoryCount)
                    {
                        _sentHistory.RemoveAt(0);
                    }
                }
            }
        }

        _logger.Info($"[Cerebrum] Dialogue input submitted (dialogue=0x{dialoguePtr:X}, length={submitted.Length}).");

        if (dialoguePtr != 0 && !string.IsNullOrWhiteSpace(submitted))
        {
            MessageSubmitted?.Invoke(dialoguePtr, submitted);
        }
        else if (dialoguePtr != 0)
        {
            FlushDialogueText(dialoguePtr, CerebrumStrings.Get(_language, "EmptyMessage"), logResult: false);
        }
    }

    public void OnCancelled(string currentText)
    {
        CancelInputMode(updateUi: true);
    }

    public void OnArrowUp() => NavigateHistory(moveUp: true);

    public void OnArrowDown() => NavigateHistory(moveUp: false);

    private void NavigateHistory(bool moveUp)
    {
        nint dialoguePtr;
        string? draft = null;
        lock (_sync)
        {
            dialoguePtr = _activeDialoguePtr;
            if (!_isInputModeActive || _sentHistory.Count == 0)
            {
                return;
            }

            if (moveUp)
            {
                if (_historyCursor == -1)
                {
                    _savedUnsentDraft = _inputBuffer.ToString();
                    _historyCursor = _sentHistory.Count - 1;
                }
                else if (_historyCursor > 0)
                {
                    _historyCursor--;
                }

                draft = _sentHistory[_historyCursor];
            }
            else if (_historyCursor != -1)
            {
                if (_historyCursor < _sentHistory.Count - 1)
                {
                    _historyCursor++;
                    draft = _sentHistory[_historyCursor];
                }
                else
                {
                    _historyCursor = -1;
                    draft = _savedUnsentDraft;
                }
            }

            if (draft is not null)
            {
                _inputBuffer.Clear();
                _inputBuffer.Append(draft);
            }
        }

        if (dialoguePtr != 0 && draft is not null)
        {
            FlushDialogueText(dialoguePtr, FormatDraft(draft), logResult: false);
        }
    }

    // ---------- Dialogue text updates ----------

    public void UpdateStreamingText(nint dialoguePtr, string accumulatedText)
    {
        if (_disposed || dialoguePtr == 0)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        long minIntervalTicks = (long)(Stopwatch.Frequency * (StreamUpdateIntervalMs / 1000.0));

        lock (_sync)
        {
            if (dialoguePtr != _activeDialoguePtr)
            {
                return;
            }

            if (now - _lastStreamUiUpdateTicks < minIntervalTicks)
            {
                return;
            }

            _lastStreamUiUpdateTicks = now;
        }

        EnqueueSetNpcText(dialoguePtr, accumulatedText, logResult: false);
    }

    public void FlushDialogueText(nint dialoguePtr, string text, bool logResult = true)
    {
        if (_disposed || dialoguePtr == 0)
        {
            return;
        }

        lock (_sync)
        {
            if (dialoguePtr != _activeDialoguePtr)
            {
                return;
            }

            _lastStreamUiUpdateTicks = Stopwatch.GetTimestamp();
        }

        EnqueueSetNpcText(dialoguePtr, text, logResult);
    }

    public bool ApplyDialogueTextOnGameThread(nint dialoguePtr, string text, bool logResult = true)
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

            if (dialogue.InvokeWithFText(UeCompatibility.SetNpcTextFunction, text))
            {
                if (logResult)
                {
                    _logger.Info($"[Cerebrum] UI update via SetNPCText succeeded (len={text.Length}, ptr=0x{dialoguePtr:X}).");
                }

                return true;
            }

            UObject? npcTextWidget = dialogue.GetObjectProperty(UeCompatibility.PropNpcText);
            if (npcTextWidget != null && npcTextWidget.IsValid)
            {
                LhStatus status = npcTextWidget.SetWidgetText(text);
                if (status == LhStatus.Ok)
                {
                    if (logResult)
                    {
                        _logger.Info($"[Cerebrum] UI update via NPCText.SetWidgetText fallback succeeded (len={text.Length}, widget=0x{npcTextWidget.Address:X}).");
                    }

                    return true;
                }

                _logger.Warn($"[Cerebrum] NPCText.SetWidgetText fallback returned status={status} (widget=0x{npcTextWidget.Address:X}).");
                return false;
            }

            _logger.Warn($"[Cerebrum] Both SetNPCText and NPCText property fallback failed on dialogue 0x{dialoguePtr:X}.");
            return false;
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum] ApplyDialogueTextOnGameThread failed: {ex.Message}");
            return false;
        }
    }

    private void EnqueueSetNpcText(nint dialoguePtr, string text, bool logResult)
    {
        _dispatcher.Enqueue(() =>
        {
            if (_disposed || dialoguePtr == 0 || dialoguePtr != ActiveDialoguePtr)
            {
                return;
            }

            ApplyDialogueTextOnGameThread(dialoguePtr, text, logResult);
        });
    }

    public void ExitInputModeSilently() => CancelInputMode(updateUi: false);

    private void CancelInputMode(bool updateUi)
    {
        nint dialoguePtr;
        lock (_sync)
        {
            _isInputModeActive = false;
            _inputBuffer.Clear();
            ReleaseCaptureLocked();
            dialoguePtr = _activeDialoguePtr;
        }

        if (updateUi && dialoguePtr != 0)
        {
            FlushDialogueText(dialoguePtr, CerebrumStrings.Get(_language, "InputCancelled"), logResult: true);
        }

        if (dialoguePtr != 0)
        {
            InputModeChanged?.Invoke(dialoguePtr, false);
        }
    }

    private void ReleaseCaptureLocked()
    {
        IDisposable? session = _captureSession;
        _captureSession = null;
        if (session is not null)
        {
            try
            {
                session.Dispose();
            }
            catch
            {
                // Ignore capture dispose errors.
            }
        }
    }

    private bool IsKeyDown(int vk)
    {
        if (vk <= 0)
        {
            return false;
        }

        if (_hotkeys is not null)
        {
            return _hotkeys.IsKeyDown(vk);
        }

        return _textInput?.IsKeyDown(vk) == true;
    }

    private static string SanitizeInputText(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(raw[i + 1]);
                    i++;
                }

                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                continue;
            }

            if (c == '\r' || c == '\n' || c == '\t')
            {
                sb.Append(' ');
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Trim();
    }

    private static string SafeTruncateUtf16(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxChars)
        {
            return text;
        }

        int len = maxChars;
        if (len > 0 && char.IsHighSurrogate(text[len - 1]))
        {
            len--;
        }

        return len > 0 ? text[..len] : string.Empty;
    }

    private string FormatDraft(string draft)
        => $"{CerebrumStrings.Get(_language, _isDevModePrefix ? "DevInputPrefix" : "InputPrefix")}{draft}_";

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_sync)
        {
            _isInputModeActive = false;
            _isPushToTalkHeld = false;
            _activeDialoguePtr = 0;
            _inputBuffer.Clear();
            ReleaseCaptureLocked();
        }
    }
}
