using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;

namespace Cerebrum.Core.Audio;

public static class NpcVoiceMapper
{
    public static VoiceProfile ResolveVoice(NpcProfile npc, CerebrumConfig config)
    {
        ArgumentNullException.ThrowIfNull(npc);
        ArgumentNullException.ThrowIfNull(config);

        if (npc.Age is <= 13)
        {
            var voiceId = ResolveConfiguredOrLocalizedVoice(config.TtsVoiceChild, "ru_child", "en_child", config.Language);
            return new VoiceProfile(voiceId, "child", Speed: 1.08f);
        }

        if (npc.Age is >= 48)
        {
            var voiceId = ResolveConfiguredOrLocalizedVoice(config.TtsVoiceElder, "ru_elder", "en_elder", config.Language);
            return new VoiceProfile(voiceId, "elder", Speed: 0.92f);
        }

        if (IsFemaleGender(npc.Gender))
        {
            var voiceId = ResolveConfiguredOrLocalizedVoice(config.TtsVoiceFemale, "ru_female", "en_female", config.Language);
            return new VoiceProfile(voiceId, "female", Speed: 1.0f);
        }

        var maleVoiceId = ResolveConfiguredOrLocalizedVoice(config.TtsVoiceMale, "ru_male", "en_male", config.Language);
        return new VoiceProfile(maleVoiceId, "male", Speed: 1.0f);
    }

    private static string ResolveConfiguredOrLocalizedVoice(
        string? configuredVoice,
        string defaultRuVoice,
        string defaultNonRuVoice,
        string? language)
    {
        var isRussian = string.IsNullOrWhiteSpace(language) ||
                        language.Trim().StartsWith("ru", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(configuredVoice))
        {
            return isRussian ? defaultRuVoice : defaultNonRuVoice;
        }

        var trimmed = configuredVoice.Trim();
        if (!isRussian && string.Equals(trimmed, defaultRuVoice, StringComparison.OrdinalIgnoreCase))
        {
            return defaultNonRuVoice;
        }

        return trimmed;
    }

    private static bool IsFemaleGender(string? gender)
    {
        if (string.IsNullOrWhiteSpace(gender))
        {
            return false;
        }

        return gender.Contains("female", StringComparison.OrdinalIgnoreCase) ||
               gender.Contains("жен", StringComparison.OrdinalIgnoreCase);
    }
}
