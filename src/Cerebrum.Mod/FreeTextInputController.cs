using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Cerebrum.Core.Localization;
using Longhouse.Butter;
using Longhouse.Core;
using Longhouse.Interop;
using Longhouse.UE5;

namespace Cerebrum.Mod;

/// <summary>
/// Manages Win32 free-text keyboard input (including Ctrl+V paste and sent-message history)
/// during an active <c>UI_Dialogue_C</c> session and throttled UI text updates strictly on the UE4 Game Thread.
/// </summary>
public sealed class FreeTextInputController : IDisposable
{
    private const int GwlPWndProc = -4;
    private const uint WmKillFocus = 0x0008;
    private const uint WmActivateApp = 0x001C;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmChar = 0x0102;
    private const uint WmSysKeyDown = 0x0104;

    private const int HookCheckIntervalMs = 1000;

    private const int VkBack = 0x08;
    private const int VkTab = 0x09;
    private const int VkReturn = 0x0D;
    private const int VkControl = 0x11;
    private const int VkEscape = 0x1B;
    private const int VkUp = 0x26;
    private const int VkDown = 0x28;
    private const int VkV = 0x56;
    private const int VkF4 = 0x73;
    private const int DefaultPushToTalkVk = 0x56;

    private const uint CfUnicodeText = 13;

    private const int MaxInputLength = 400;
    private const int MaxSentHistoryCount = 20;
    private const int StreamUpdateIntervalMs = 70;
    private const int SwallowExpiryMs = 500;

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

    private readonly IGameThreadDispatcher _dispatcher;
    private readonly ILogger _logger;
    private readonly object _sync = new();
    private readonly StringBuilder _inputBuffer = new();
    private readonly List<string> _sentHistory = new(MaxSentHistoryCount + 1);
    private int _historyCursor = -1;
    private string _savedUnsentDraft = string.Empty;

    private WndProcDelegate? _wndProcDelegate;
    private nint _hookedHwnd;
    private nint _originalWndProc;

    private volatile bool _isEnabled = true;
    private volatile bool _isInputModeActive;
    private volatile bool _isBusy;
    private volatile bool _disposed;
    private volatile int _toggleHotkeyVk = VkTab;
    private volatile bool _isPushToTalkEnabled;
    private volatile int _pushToTalkVk = DefaultPushToTalkVk;
    private volatile bool _isDevModePrefix;
    private volatile bool _isPushToTalkHeld;
    private volatile string _language = "ru";
    private nint _activeDialoguePtr;
    private long _lastStreamUiUpdateTicks;
    private long _lastHookCheckTicks;
    private long _swallowEnterUpUntilTicks;
    private long _swallowEscapeUpUntilTicks;
    private long _swallowToggleUpUntilTicks;

    public event Action<nint, string>? MessageSubmitted;
    public event Action<nint>? PushToTalkPressed;
    public event Action<nint>? PushToTalkReleased;
    public event Action<nint, bool>? InputModeChanged;
    public event Action<nint>? NpcCardTogglePressed;

    public string Language
    {
        get => _language;
        set => _language = string.IsNullOrWhiteSpace(value) ? "ru" : value.Trim();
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

    public nint HookedHwnd
    {
        get
        {
            lock (_sync)
            {
                return _hookedHwnd;
            }
        }
    }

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

    public FreeTextInputController(IGameThreadDispatcher dispatcher, ILogger logger)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool EnsureHookInstalledThrottled()
    {
        if (_disposed || !OperatingSystem.IsWindows())
        {
            return false;
        }

        if (_hookedHwnd != 0)
        {
            long now = Stopwatch.GetTimestamp();
            long minIntervalTicks = (long)(Stopwatch.Frequency * (HookCheckIntervalMs / 1000.0));
            if (now - Volatile.Read(ref _lastHookCheckTicks) < minIntervalTicks)
            {
                return true;
            }
        }

        Volatile.Write(ref _lastHookCheckTicks, Stopwatch.GetTimestamp());
        return EnsureHookInstalled();
    }

    public bool EnsureHookInstalled()
    {
        if (_disposed || !OperatingSystem.IsWindows())
        {
            return false;
        }

        lock (_sync)
        {
            if (_hookedHwnd != 0 && IsWindow(_hookedHwnd))
            {
                return true;
            }

            DetachHookLocked();

            nint hwnd = FindProcessGameWindow();
            if (hwnd == 0)
            {
                return false;
            }

            _wndProcDelegate = CustomWndProc;
            nint newProcPtr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
            nint prevProc = SetWindowLongPtr(hwnd, GwlPWndProc, newProcPtr);

            if (prevProc == 0)
            {
                int err = Marshal.GetLastWin32Error();
                _logger.Warn($"[Cerebrum] Failed to subclass game window 0x{hwnd:X} (Win32 error {err}). Free-text input unavailable.");
                _wndProcDelegate = null;
                return false;
            }

            _hookedHwnd = hwnd;
            _originalWndProc = prevProc;
            _logger.Info($"[Cerebrum] FreeTextInputController attached to game window HWND=0x{hwnd:X} (origWndProc=0x{prevProc:X}).");
            return true;
        }
    }

    public void OnDialogueOpened(nint dialoguePtr)
    {
        if (_disposed)
        {
            return;
        }

        EnsureHookInstalled();

        lock (_sync)
        {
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
        if (_disposed || !_isEnabled || _isBusy)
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

            _isInputModeActive = true;
            _inputBuffer.Clear();
            if (text.Length > 0)
            {
                _inputBuffer.Append(text);
            }

            _historyCursor = -1;
            _savedUnsentDraft = string.Empty;
        }

        EnsureHookInstalled();
        _logger.Info($"[Cerebrum] EnterInputMode activated for dialogue 0x{dialoguePtr:X} (prefillLen={text.Length}, hwnd=0x{HookedHwnd:X}).");
        FlushDialogueText(dialoguePtr, FormatDraft(text), logResult: true);
        InputModeChanged?.Invoke(dialoguePtr, true);
        return true;
    }

    /// <summary>
    /// Updates <c>UI_Dialogue_C</c> text during LLM streaming, throttled to ~70ms to avoid spamming ProcessEvent.
    /// </summary>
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

    /// <summary>
    /// Immediately dispatches text to <c>UI_Dialogue_C</c> on the UE4 Game Thread, bypassing throttling.
    /// </summary>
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

    /// <summary>
    /// Applies text to <c>UI_Dialogue_C</c> on the UE4 Game Thread using <c>SetNPCText</c>,
    /// with fallback to <c>NPCText.SetWidgetText</c> if <c>InvokeWithFText</c> returns false.
    /// Must only be called on the UE4 Game Thread.
    /// </summary>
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

    private nint CustomWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            if (!_disposed && _isEnabled && ActiveDialoguePtr != 0)
            {
                if ((msg == WmKillFocus || (msg == WmActivateApp && wParam == 0)) && _isPushToTalkHeld)
                {
                    _isPushToTalkHeld = false;
                    nint dlg = ActiveDialoguePtr;
                    if (dlg != 0)
                    {
                        PushToTalkReleased?.Invoke(dlg);
                    }
                }

                if (HandleDialogueMessage(msg, wParam, lParam))
                {
                    return 0;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum] Error in CustomWndProc: {ex.Message}");
        }

        nint orig = _originalWndProc;
        return orig != 0 ? CallWindowProc(orig, hWnd, msg, wParam, lParam) : DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private bool HandleDialogueMessage(uint msg, nuint wParam, nint lParam)
    {
        if (msg == WmKeyUp)
        {
            int vkUp = (int)(wParam & 0xFFFF);

            if (vkUp == _pushToTalkVk && _isPushToTalkHeld)
            {
                _isPushToTalkHeld = false;
                nint dlg = ActiveDialoguePtr;
                if (dlg != 0)
                {
                    PushToTalkReleased?.Invoke(dlg);
                }

                return true;
            }

            if (vkUp == VkReturn && ConsumeSwallowFlag(ref _swallowEnterUpUntilTicks))
            {
                return true;
            }

            if (vkUp == VkEscape && ConsumeSwallowFlag(ref _swallowEscapeUpUntilTicks))
            {
                return true;
            }

            if (vkUp == _toggleHotkeyVk && ConsumeSwallowFlag(ref _swallowToggleUpUntilTicks))
            {
                return true;
            }

            return _isInputModeActive;
        }

        if (msg == WmChar)
        {
            if (_isPushToTalkHeld)
            {
                return true;
            }

            char ch = (char)(wParam & 0xFFFF);

            if ((ch == '\r' || ch == '\n') && IsSwallowActive(ref _swallowEnterUpUntilTicks))
            {
                return true;
            }

            if (ch == '\x1b' && IsSwallowActive(ref _swallowEscapeUpUntilTicks))
            {
                return true;
            }

            if (ch == '\t' && IsSwallowActive(ref _swallowToggleUpUntilTicks))
            {
                return true;
            }

            if (!_isInputModeActive)
            {
                return false;
            }

            if (char.IsControl(ch))
            {
                return true;
            }

            nint dialoguePtr;
            string draft;
            lock (_sync)
            {
                if (_inputBuffer.Length < MaxInputLength)
                {
                    _inputBuffer.Append(ch);
                }

                _historyCursor = -1;
                dialoguePtr = _activeDialoguePtr;
                draft = _inputBuffer.ToString();
            }

            if (dialoguePtr != 0)
            {
                FlushDialogueText(dialoguePtr, FormatDraft(draft), logResult: false);
            }

            return true;
        }

        if (msg == WmKeyDown)
        {
            int vk = (int)(wParam & 0xFFFF);

            if (vk == VkF4)
            {
                if (_isBusy)
                {
                    return true;
                }

                nint dlg = ActiveDialoguePtr;
                if (dlg == 0)
                {
                    return false;
                }

                bool isRepeat = ((long)lParam & (1L << 30)) != 0;
                if (!isRepeat)
                {
                    NpcCardTogglePressed?.Invoke(dlg);
                }

                return true;
            }

            if (vk == _toggleHotkeyVk)
            {
                ArmSwallowFlag(ref _swallowToggleUpUntilTicks);

                if (_isBusy)
                {
                    return true;
                }

                nint dialoguePtr;
                bool nowActive;
                lock (_sync)
                {
                    dialoguePtr = _activeDialoguePtr;
                    if (dialoguePtr == 0)
                    {
                        return false;
                    }

                    _isInputModeActive = !_isInputModeActive;
                    nowActive = _isInputModeActive;
                    if (!nowActive)
                    {
                        _inputBuffer.Clear();
                    }
                }

                _logger.Info($"[Cerebrum] Key Tab pressed in dialogue 0x{dialoguePtr:X}: free-text mode={(nowActive ? "ON" : "OFF")}.");

                if (nowActive)
                {
                    FlushDialogueText(dialoguePtr, FormatDraft(string.Empty), logResult: true);
                }
                else
                {
                    FlushDialogueText(dialoguePtr, CerebrumStrings.Get(_language, "InputDisabled"), logResult: true);
                }

                InputModeChanged?.Invoke(dialoguePtr, nowActive);
                return true;
            }

            if (!_isInputModeActive)
            {
                if (_isPushToTalkEnabled && !_isBusy && vk == _pushToTalkVk)
                {
                    bool isRepeat = ((long)lParam & (1L << 30)) != 0;
                    if (!isRepeat && !_isPushToTalkHeld)
                    {
                        _isPushToTalkHeld = true;
                        nint dlg = ActiveDialoguePtr;
                        if (dlg != 0)
                        {
                            PushToTalkPressed?.Invoke(dlg);
                        }
                    }

                    return true;
                }

                return false;
            }

            if (vk == VkEscape)
            {
                ArmSwallowFlag(ref _swallowEscapeUpUntilTicks);
                _logger.Info("[Cerebrum] Key Esc pressed in dialogue: cancelling free-text input.");
                CancelInputMode(updateUi: true);
                return true;
            }

            // Ctrl+V paste from Windows clipboard.
            if (vk == VkV && (GetKeyState(VkControl) & 0x8000) != 0)
            {
                string pasted = ReadClipboardUnicodeText();
                if (!string.IsNullOrEmpty(pasted))
                {
                    nint dialoguePtr;
                    string draft;
                    lock (_sync)
                    {
                        int remaining = MaxInputLength - _inputBuffer.Length;
                        if (remaining > 0)
                        {
                            _inputBuffer.Append(SafeTruncateUtf16(pasted, remaining));
                        }

                        _historyCursor = -1;
                        dialoguePtr = _activeDialoguePtr;
                        draft = _inputBuffer.ToString();
                    }

                    if (dialoguePtr != 0)
                    {
                        FlushDialogueText(dialoguePtr, FormatDraft(draft), logResult: false);
                    }
                }

                return true;
            }

            if (vk == VkUp || vk == VkDown)
            {
                nint dialoguePtr;
                string? draft = null;
                lock (_sync)
                {
                    dialoguePtr = _activeDialoguePtr;
                    if (_sentHistory.Count > 0)
                    {
                        if (vk == VkUp)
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

                        if (draft != null)
                        {
                            _inputBuffer.Clear();
                            _inputBuffer.Append(draft);
                        }
                    }
                }

                if (dialoguePtr != 0 && draft != null)
                {
                    FlushDialogueText(dialoguePtr, FormatDraft(draft), logResult: false);
                }

                return true;
            }

            if (vk == VkBack)
            {
                nint dialoguePtr;
                string draft;
                lock (_sync)
                {
                    if (_inputBuffer.Length > 0)
                    {
                        int removeCount = _inputBuffer.Length >= 2 &&
                            char.IsLowSurrogate(_inputBuffer[^1]) &&
                            char.IsHighSurrogate(_inputBuffer[^2])
                            ? 2
                            : 1;
                        _inputBuffer.Length -= removeCount;
                    }

                    _historyCursor = -1;
                    dialoguePtr = _activeDialoguePtr;
                    draft = _inputBuffer.ToString();
                }

                if (dialoguePtr != 0)
                {
                    FlushDialogueText(dialoguePtr, FormatDraft(draft), logResult: false);
                }

                return true;
            }

            if (vk == VkReturn)
            {
                ArmSwallowFlag(ref _swallowEnterUpUntilTicks);

                nint dialoguePtr;
                string submitted;
                lock (_sync)
                {
                    dialoguePtr = _activeDialoguePtr;
                    submitted = _inputBuffer.ToString().Trim();
                    _inputBuffer.Clear();
                    _historyCursor = -1;
                    _savedUnsentDraft = string.Empty;
                    _isInputModeActive = false;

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

                _logger.Info($"[Cerebrum] Key Enter pressed in dialogue 0x{dialoguePtr:X}: submitted length={submitted.Length}.");

                if (dialoguePtr != 0 && !string.IsNullOrWhiteSpace(submitted))
                {
                    MessageSubmitted?.Invoke(dialoguePtr, submitted);
                }
                else if (dialoguePtr != 0)
                {
                    FlushDialogueText(dialoguePtr, CerebrumStrings.Get(_language, "EmptyMessage"), logResult: false);
                }

                return true;
            }

            return true;
        }

        if (!_isInputModeActive)
        {
            return false;
        }

        return msg == WmSysKeyDown;
    }

    private string ReadClipboardUnicodeText()
    {
        if (!OperatingSystem.IsWindows())
        {
            return string.Empty;
        }

        try
        {
            if (!OpenClipboard(_hookedHwnd != 0 ? _hookedHwnd : 0))
            {
                return string.Empty;
            }

            try
            {
                nint handle = GetClipboardData(CfUnicodeText);
                if (handle == 0)
                {
                    return string.Empty;
                }

                nint ptr = GlobalLock(handle);
                if (ptr == 0)
                {
                    return string.Empty;
                }

                try
                {
                    string? raw = Marshal.PtrToStringUni(ptr);
                    return SanitizeInputText(raw);
                }
                finally
                {
                    _ = GlobalUnlock(handle);
                }
            }
            finally
            {
                _ = CloseClipboard();
            }
        }
        catch
        {
            return string.Empty;
        }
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

    private static void ArmSwallowFlag(ref long untilTicks)
    {
        long expiry = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * (SwallowExpiryMs / 1000.0));
        Volatile.Write(ref untilTicks, expiry);
    }

    private static bool IsSwallowActive(ref long untilTicks)
    {
        long expiry = Volatile.Read(ref untilTicks);
        if (expiry == 0)
        {
            return false;
        }

        if (Stopwatch.GetTimestamp() <= expiry)
        {
            return true;
        }

        Volatile.Write(ref untilTicks, 0);
        return false;
    }

    private static bool ConsumeSwallowFlag(ref long untilTicks)
    {
        long expiry = Interlocked.Exchange(ref untilTicks, 0);
        return expiry != 0 && Stopwatch.GetTimestamp() <= expiry;
    }

    private string FormatDraft(string draft)
        => $"{CerebrumStrings.Get(_language, _isDevModePrefix ? "DevInputPrefix" : "InputPrefix")}{draft}_";

    private static nint FindProcessGameWindow()
    {
        uint currentPid = (uint)Environment.ProcessId;

        nint foreground = GetForegroundWindow();
        if (foreground != 0)
        {
            _ = GetWindowThreadProcessId(foreground, out uint fgPid);
            if (fgPid == currentPid && IsWindowVisible(foreground))
            {
                return foreground;
            }
        }

        try
        {
            using var proc = Process.GetCurrentProcess();
            if (proc.MainWindowHandle != 0 && IsWindow(proc.MainWindowHandle))
            {
                return proc.MainWindowHandle;
            }
        }
        catch
        {
            // Ignore process handle lookup failures.
        }

        return 0;
    }

    private void DetachHookLocked()
    {
        if (_hookedHwnd != 0 && _originalWndProc != 0)
        {
            nint oldHwnd = _hookedHwnd;
            if (IsWindow(_hookedHwnd))
            {
                _ = SetWindowLongPtr(_hookedHwnd, GwlPWndProc, _originalWndProc);
            }

            _hookedHwnd = 0;
            _originalWndProc = 0;
            _wndProcDelegate = null;
            _logger.Info($"[Cerebrum] FreeTextInputController detached from HWND=0x{oldHwnd:X}.");
        }
    }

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
            DetachHookLocked();
        }
    }

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern nint CallWindowProc(nint lpPrevWndFunc, nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern nint DefWindowProc(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);
}
