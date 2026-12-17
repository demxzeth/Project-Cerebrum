namespace Cerebrum.Core.Localization;

public static class CerebrumStrings
{
    private static readonly Dictionary<string, string> RuStrings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DialogButtonLabel"] = "[PC] - Диалог",
        ["InputPromptPlaceholderButton"] = "Введите ваш запрос к NPC в строке ниже",
        ["InputPrefix"] = "[Вы]: ",
        ["GeneratingBase"] = "Генерация ответа",
        ["VoiceInputStatus"] = "[Голосовой ввод...]",
        ["MicErrorStatus"] = "[Ошибка микрофона]",
        ["NoVoiceRecorded"] = "[Голос не записан]",
        ["RecognizingSpeech"] = "[Распознавание речи...]",
        ["SpeechNotRecognized"] = "[Речь не распознана]",
        ["SttServerError"] = "[Ошибка STT сервера]",
        ["ConfirmActionPrompt"] = "[Подтвердить действие? Введите Да / Нет]",
        ["ActionCancelled"] = "[Действие отменено]",
        ["ActionFailed"] = "[Не удалось выполнить действие]",
        ["InputCancelled"] = "[Ввод отменён]",
        ["InputDisabled"] = "[Свободный ввод выключен]",
        ["EmptyMessage"] = "[Пустое сообщение]",
        ["NpcNotRecognizedNote"] = "(примечание: NPC не распознан в текущем диалоге)",

        ["McmEnableAiDialogue"] = "Включить AI-диалоги (Project Cerebrum)",
        ["McmEnableStreaming"] = "Потоковый вывод ответа (Streaming)",
        ["McmEnableToolCalling"] = "Игровые действия NPC (Tool Calling)",
        ["McmEnableInventoryAndCoinActions"] = "Экономика: монеты, предметы и торг",
        ["McmEnableCompanionAndMovementActions"] = "Спутники: следование, охота, проводник, эмоции",
        ["McmEnableDynamicQuestsAndLoans"] = "Поручения, долги, управление деревней и детектив",
        ["McmEnableSocialAndProactiveEvents"] = "Социум: диалоги на троих, семья, слухи, оклики",
        ["McmEnableAmbientChatter"] = "Ежедневные фоновые реплики прохожих",
        ["McmTemperature"] = "Температура генерации (креативность)",
        ["McmProvider"] = "Провайдер LLM",
        ["McmApiBaseUrl"] = "Endpoint URL",
        ["McmModel"] = "Модель LLM",
        ["McmApiKey"] = "API Key",
        ["McmLanguage"] = "Язык диалогов (ru / en)",
        ["McmEnableTts"] = "Озвучка NPC (локальный TTS)",
        ["McmTtsEndpointUrl"] = "TTS Endpoint URL",
        ["McmEnableStt"] = "Голосовой ввод (Push-to-Talk V)",
        ["McmSttEndpointUrl"] = "STT Whisper URL",
        ["McmSttMicrophone"] = "Микрофон (STT)",
        ["McmMicDefaultWindows"] = "По умолчанию (Windows)",

        ["ToolInvalidPlayerName"] = "Некорректное имя игрока.",
        ["ToolRememberedName"] = "Запомнил имя игрока: {0}",
        ["ToolSaveNameError"] = "Не удалось сохранить имя игрока: {0}",
        ["ToolDialogueInactive"] = "Диалог уже закрыт.",
        ["ToolDialogueInvalid"] = "Диалоговое окно недействительно.",
        ["ToolUnknownAction"] = "Неизвестное действие: {0}",
        ["ToolExecutionError"] = "Ошибка выполнения действия: {0}",
        ["ToolInvalidDelta"] = "Некорректное значение изменения.",
        ["ToolMissingReplyHint"] = "Не указан тип ответа.",
        ["ToolReplyBoxNotFound"] = "Список ответов не найден.",
        ["ToolReplyBoxEmpty"] = "Список ответов пуст.",
        ["ToolReplyNoMatch"] = "Не найден подходящий вариант ответа ({0}).",
        ["ToolReplySelected"] = "Выбран вариант ответа: {0}",
        ["ToolReplyClickFailed"] = "Не удалось нажать вариант ответа: {0}",
        ["ToolCoinsGiven"] = "Получено монет: +{0}",
        ["ToolCoinsTaken"] = "Передано монет: -{0}",
        ["ToolCoinsInsufficient"] = "Недостаточно монет (нужно {0}, есть {1}).",
        ["ToolAllowanceExceeded"] = "Дневной лимит подарков для этого жителя исчерпан.",
        ["ToolItemGiven"] = "Получен предмет: {0} x{1}",
        ["ToolItemTaken"] = "Передан предмет: {0} x{1}",
        ["ToolItemNotFound"] = "Предмет '{0}' не найден или его недостаточно.",
        ["ToolCarryAdded"] = "Спутник взял груз: {0} x{1}",
        ["ToolCarryReturned"] = "Спутник вернул переносимые вещи ({0} шт.).",
        ["ToolCarryUnloaded"] = "Спутник выгрузил вещи на склад/игроку ({0} шт.).",
        ["ToolCarryOverweight"] = "Спутник не может нести больше 45 кг (сейчас {0:0.#} кг).",
        ["ToolBargainApplied"] = "Договорённость о цене ({0}% к покупкам) для этого торговца.",
        ["ToolFollowStarted"] = "{0} теперь следует за вами ({1}).",
        ["ToolFollowStopped"] = "{0} возвращается к своим делам.",
        ["ToolHuntStarted"] = "{0} наготове для охоты и защиты.",
        ["ToolGuideStarted"] = "{0} ведёт вас к цели: {1}",
        ["ToolGuideNotFound"] = "Не удалось найти точку или ориентир '{0}'.",
        ["ToolEmotePlayed"] = "{0}: жест ({1})",
        ["ToolFavorCreated"] = "Новое поручение: принести {0} x{1} (награда {2} монет, +{3} реп.).",
        ["ToolFavorCompleted"] = "Поручение выполнено! Награда: +{0} монет, +{1} репутации династии.",
        ["ToolFavorMissingItems"] = "Для поручения не хватает: {0} (нужно {1}).",
        ["ToolWorkplaceAssigned"] = "{0} назначен(а) на работу: {1}",
        ["ToolProductionUpdated"] = "Производство в '{0}' сфокусировано на {1} ({2}%).",
        ["ToolLoanIssued"] = "Получен займ {0} монет (вернуть {1} до дня {2}).",
        ["ToolLoanRepaid"] = "Долг {0} монет полностью погашен.",
        ["ToolLoanBlockedOverdue"] = "В кредите отказано: у вас есть просроченный долг!",
        ["ToolIncidentResolved"] = "Инцидент урегулирован ({0}).",
        ["ToolRecruitSuccess"] = "{0} присоединился(-ась) к вашей деревне!",
        ["ToolRecruitFailed"] = "Не удалось завербовать {0}.",
        ["ToolHeirMentored"] = "Урок наследнику засчитан: {0} ({1}).",
        ["ToolHeirCooldown"] = "Наследник уже усвоил урок на сегодня — вернитесь завтра.",
        ["ToolNoActiveIncident"] = "В поселении сейчас нет активного спора или инцидента.",
        ["ToolFeatureDisabled"] = "Эта группа игровых действий отключена в настройках (MCM).",
        ["MenuButtonLabel"] = "[Project Cerebrum]",
        ["DevDialogButtonLabel"] = "[PC - DEV] - Диалог",
        ["BackButtonLabel"] = "Назад",
        ["DevInputPrefix"] = "[DEV]: ",
        ["DevModeEntered"] = "[DEV-режим: проверка тулзов и контекста]",
        ["NpcCardTitle"] = "Карточка NPC",
        ["NpcCardSkills"] = "Навыки",
        ["NpcCardNoHistory"] = "История пуста",
        ["NpcCardHint"] = "F4 — карточка NPC"
    };

    private static readonly Dictionary<string, string> EnStrings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DialogButtonLabel"] = "[PC] - Dialogue",
        ["InputPromptPlaceholderButton"] = "Type your message to the NPC below",
        ["InputPrefix"] = "[You]: ",
        ["GeneratingBase"] = "Generating reply",
        ["VoiceInputStatus"] = "[Voice input...]",
        ["MicErrorStatus"] = "[Microphone error]",
        ["NoVoiceRecorded"] = "[No voice recorded]",
        ["RecognizingSpeech"] = "[Recognizing speech...]",
        ["SpeechNotRecognized"] = "[Speech not recognized]",
        ["SttServerError"] = "[STT server error]",
        ["ConfirmActionPrompt"] = "[Confirm action? Type Yes / No]",
        ["ActionCancelled"] = "[Action cancelled]",
        ["ActionFailed"] = "[Action failed]",
        ["InputCancelled"] = "[Input cancelled]",
        ["InputDisabled"] = "[Free-text input disabled]",
        ["EmptyMessage"] = "[Empty message]",
        ["NpcNotRecognizedNote"] = "(note: NPC not recognized in current dialogue)",

        ["McmEnableAiDialogue"] = "Enable AI Dialogue (Project Cerebrum)",
        ["McmEnableStreaming"] = "Stream NPC Replies",
        ["McmEnableToolCalling"] = "NPC Gameplay Actions (Tool Calling)",
        ["McmEnableInventoryAndCoinActions"] = "Economy: Coins, Items & Bargaining",
        ["McmEnableCompanionAndMovementActions"] = "Companions: Follow, Hunt, Guide & Emotes",
        ["McmEnableDynamicQuestsAndLoans"] = "Favors, Loans, Village Mgmt & Investigations",
        ["McmEnableSocialAndProactiveEvents"] = "Social: Group Talk, Heir, Gifts, Crime & Hails",
        ["McmEnableAmbientChatter"] = "Daily Ambient Villager Chatter",
        ["McmTemperature"] = "Generation Temperature (Creativity)",
        ["McmProvider"] = "LLM Provider",
        ["McmApiBaseUrl"] = "Endpoint URL",
        ["McmModel"] = "LLM Model",
        ["McmApiKey"] = "API Key",
        ["McmLanguage"] = "Dialogue Language (ru / en)",
        ["McmEnableTts"] = "NPC Voice Synthesis (Local TTS)",
        ["McmTtsEndpointUrl"] = "TTS Endpoint URL",
        ["McmEnableStt"] = "Voice Input (Push-to-Talk V)",
        ["McmSttEndpointUrl"] = "STT Whisper URL",
        ["McmSttMicrophone"] = "Microphone (STT)",
        ["McmMicDefaultWindows"] = "Default (Windows)",

        ["ToolInvalidPlayerName"] = "Invalid player name.",
        ["ToolRememberedName"] = "Remembered player name: {0}",
        ["ToolSaveNameError"] = "Failed to save player name: {0}",
        ["ToolDialogueInactive"] = "Dialogue is no longer active.",
        ["ToolDialogueInvalid"] = "Dialogue widget is invalid.",
        ["ToolUnknownAction"] = "Unknown action: {0}",
        ["ToolExecutionError"] = "Action execution error: {0}",
        ["ToolInvalidDelta"] = "Invalid adjustment delta.",
        ["ToolMissingReplyHint"] = "Missing reply hint.",
        ["ToolReplyBoxNotFound"] = "Reply list not found.",
        ["ToolReplyBoxEmpty"] = "Reply list is empty.",
        ["ToolReplyNoMatch"] = "No matching reply option found ({0}).",
        ["ToolReplySelected"] = "Selected reply option: {0}",
        ["ToolReplyClickFailed"] = "Failed to click reply option: {0}",
        ["ToolCoinsGiven"] = "Received coins: +{0}",
        ["ToolCoinsTaken"] = "Paid coins: -{0}",
        ["ToolCoinsInsufficient"] = "Not enough coins (need {0}, have {1}).",
        ["ToolAllowanceExceeded"] = "Daily gift allowance reached for this villager.",
        ["ToolItemGiven"] = "Received item: {0} x{1}",
        ["ToolItemTaken"] = "Gave item: {0} x{1}",
        ["ToolItemNotFound"] = "Item '{0}' was not found or insufficient quantity.",
        ["ToolCarryAdded"] = "Companion took item to carry: {0} x{1}",
        ["ToolCarryReturned"] = "Companion returned carried items ({0} stacks).",
        ["ToolCarryUnloaded"] = "Companion unloaded carried items to storage/player ({0} stacks).",
        ["ToolCarryOverweight"] = "Companion carry limit of 45 kg reached ({0:0.#} kg used).",
        ["ToolBargainApplied"] = "Trade price modifier active ({0}% buy adjustment).",
        ["ToolFollowStarted"] = "{0} is now following you ({1}).",
        ["ToolFollowStopped"] = "{0} returns to daily routine.",
        ["ToolHuntStarted"] = "{0} is ready to hunt and defend you.",
        ["ToolGuideStarted"] = "{0} is leading you to: {1}",
        ["ToolGuideNotFound"] = "Could not locate destination '{0}'.",
        ["ToolEmotePlayed"] = "{0}: emote ({1})",
        ["ToolFavorCreated"] = "New favor accepted: bring {0} x{1} (reward {2} coins, +{3} rep).",
        ["ToolFavorCompleted"] = "Favor completed! Reward: +{0} coins, +{1} dynasty reputation.",
        ["ToolFavorMissingItems"] = "Missing favor items: {0} (need {1}).",
        ["ToolWorkplaceAssigned"] = "Assigned {0} to workplace: {1}",
        ["ToolProductionUpdated"] = "Set '{0}' production focus to {1} ({2}%).",
        ["ToolLoanIssued"] = "Loan received: {0} coins (repay {1} by day {2}).",
        ["ToolLoanRepaid"] = "Loan of {0} coins repaid in full.",
        ["ToolLoanBlockedOverdue"] = "Loan refused: you have an overdue unpaid debt!",
        ["ToolIncidentResolved"] = "Village incident resolved ({0}).",
        ["ToolRecruitSuccess"] = "{0} joined your village!",
        ["ToolRecruitFailed"] = "Could not recruit {0}.",
        ["ToolHeirMentored"] = "Heir mentored in {0} ({1}).",
        ["ToolHeirCooldown"] = "Heir already completed today's lesson — return tomorrow.",
        ["ToolNoActiveIncident"] = "There is no active village dispute or incident to resolve right now.",
        ["ToolFeatureDisabled"] = "This gameplay action group is disabled in Mod Settings (MCM).",
        ["MenuButtonLabel"] = "[Project Cerebrum]",
        ["DevDialogButtonLabel"] = "[PC - DEV] - Dialogue",
        ["BackButtonLabel"] = "Back",
        ["DevInputPrefix"] = "[DEV]: ",
        ["DevModeEntered"] = "[DEV mode: tool & context diagnostics]",
        ["NpcCardTitle"] = "NPC Profile",
        ["NpcCardSkills"] = "Skills",
        ["NpcCardNoHistory"] = "No recent dialogue",
        ["NpcCardHint"] = "F4 — NPC card"
    };

    public static bool IsRussian(string? language) =>
        !string.IsNullOrWhiteSpace(language) &&
        language.Trim().StartsWith("ru", StringComparison.OrdinalIgnoreCase);

    public static string Get(string? language, string key, params object[] args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        string template;
        if (IsRussian(language) && RuStrings.TryGetValue(key, out var ruValue))
        {
            template = ruValue;
        }
        else if (EnStrings.TryGetValue(key, out var enValue))
        {
            template = enValue;
        }
        else
        {
            return key;
        }

        return args is { Length: > 0 }
            ? string.Format(template, args)
            : template;
    }
}
