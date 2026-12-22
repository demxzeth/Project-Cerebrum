using Cerebrum.Core.Config;
using Longhouse.Butter;
using Longhouse.Game;

namespace Cerebrum.Mod;

/// <summary>
/// Routes overlay notifications and keyed toasts into Medieval Dynasty's vanilla in-game chat (<c>Y</c>)
/// when <see cref="CerebrumConfig.RouteNotificationsToGameChat"/> is enabled and the player is in the live world.
/// Falls back transparently to the native layered overlay in menus or when chat is unavailable.
/// </summary>
public sealed class ChatRoutingOverlayService : IOverlayNotificationService
{
    private const string LlmTestToastKey = "cerebrum_llm_test";
    private const string GroupDialogueToastKey = "cerebrum_group_dialogue";
    private const string NpcCardToastKey = "cerebrum_npc_card";

    private readonly IOverlayNotificationService? _inner;
    private readonly IGameChatService? _gameChat;
    private readonly IGameThreadDispatcher? _dispatcher;
    private readonly Func<CerebrumConfig> _configProvider;

    private readonly object _sync = new();
    private readonly HashSet<string> _activeChatKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _lastChatKeyText = new(StringComparer.OrdinalIgnoreCase);

    public ChatRoutingOverlayService(
        IOverlayNotificationService? inner,
        IGameChatService? gameChat,
        IGameThreadDispatcher? dispatcher,
        Func<CerebrumConfig> configProvider)
    {
        _inner = inner;
        _gameChat = gameChat;
        _dispatcher = dispatcher;
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
    }

    public void ShowToast(string text, OverlayToastSeverity severity = OverlayToastSeverity.Info, float durationSeconds = 8f)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (_configProvider().RouteNotificationsToGameChat && _gameChat is not null)
        {
            TryPostToChatOrFallback(text, severity, () => _inner?.ShowToast(text, severity, durationSeconds));
            return;
        }

        _inner?.ShowToast(text, severity, durationSeconds);
    }

    public void ShowOrUpdateToast(string key, string text, OverlayToastSeverity severity = OverlayToastSeverity.Info, float durationSeconds = 8f)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        bool routeToChat =
            !string.Equals(key, LlmTestToastKey, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(key, NpcCardToastKey, StringComparison.OrdinalIgnoreCase) &&
            _configProvider().RouteNotificationsToGameChat &&
            _gameChat is not null;

        if (!routeToChat)
        {
            _inner?.ShowOrUpdateToast(key, text, severity, durationSeconds);
            return;
        }

        if (string.Equals(key, GroupDialogueToastKey, StringComparison.OrdinalIgnoreCase))
        {
            // Keep the chat clean: post the group-dialogue notification only once per active session.
            bool shouldPost;
            lock (_sync)
            {
                shouldPost = _activeChatKeys.Add(key);
            }

            if (!shouldPost)
            {
                return;
            }

            TryPostToChatOrFallback(text, severity, () =>
            {
                lock (_sync)
                {
                    _activeChatKeys.Remove(key);
                }

                _inner?.ShowOrUpdateToast(key, text, severity, durationSeconds);
            });
            return;
        }

        bool textChanged;
        lock (_sync)
        {
            if (_lastChatKeyText.TryGetValue(key, out string? prev) && string.Equals(prev, text, StringComparison.Ordinal))
            {
                textChanged = false;
            }
            else
            {
                _lastChatKeyText[key] = text;
                textChanged = true;
            }
        }

        if (!textChanged)
        {
            return;
        }

        TryPostToChatOrFallback(text, severity, () => _inner?.ShowOrUpdateToast(key, text, severity, durationSeconds));
    }

    public void DismissToast(string key)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            lock (_sync)
            {
                _activeChatKeys.Remove(key);
                _lastChatKeyText.Remove(key);
            }
        }

        _inner?.DismissToast(key);
    }

    public void SetBanner(string text, bool visible)
        => _inner?.SetBanner(text, visible);

    public void ClearBanner()
        => _inner?.ClearBanner();

    public void ShowModalWizard(
        string id,
        string title,
        IReadOnlyList<string> pages,
        string primaryButtonLabel,
        string closeButtonLabel,
        Action<bool>? onClosed = null)
        => _inner?.ShowModalWizard(id, title, pages, primaryButtonLabel, closeButtonLabel, onClosed);

    public void CloseModal()
        => _inner?.CloseModal();

    private void TryPostToChatOrFallback(string text, OverlayToastSeverity severity, Action fallback)
    {
        void Post()
        {
            bool sent = false;
            try
            {
                if (_gameChat is { IsAvailable: true })
                {
                    sent = _gameChat.SendSystemMessage(text, severity);
                }
            }
            catch
            {
                sent = false;
            }

            if (!sent)
            {
                fallback();
            }
        }

        if (_dispatcher is not null)
        {
            _dispatcher.Enqueue(Post);
        }
        else
        {
            Post();
        }
    }
}
