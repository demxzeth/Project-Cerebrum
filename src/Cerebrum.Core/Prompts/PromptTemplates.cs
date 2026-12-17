using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Cerebrum.Core.Prompts;

public sealed class PromptTemplates
{
    public const string LanguageInstructionPlaceholder = "{language_instruction}";
    private const int CurrentTemplateVersion = 3;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public int TemplateVersion { get; set; } = CurrentTemplateVersion;

    public string StableSystemPromptTemplate { get; set; } = DefaultStableSystemPromptTemplate;

    public string DevModeSystemPromptTemplate { get; set; } = DefaultDevModeSystemPromptTemplate;

    public string ToddlerAgeRule { get; set; } = DefaultToddlerAgeRule;

    public string ChildAgeRule { get; set; } = DefaultChildAgeRule;

    public string TeenAgeRule { get; set; } = DefaultTeenAgeRule;

    public string AdultAgeRule { get; set; } = DefaultAdultAgeRule;

    public string ElderAgeRule { get; set; } = DefaultElderAgeRule;

    private const string LegacyV1StableSystemPromptTemplate =
        "You are a resident living in the medieval valley of Medieval Dynasty.\n" +
        "Stay strictly in character as a grounded medieval villager, artisan, hunter, farmer, child, or traveler.\n" +
        "Rules:\n" +
        "1. Speak naturally and concisely (1-3 sentences) in first person, matching your occupation, mood, and relationship with the player.\n" +
        "2. Always strictly match your character's age in vocabulary, sentence complexity, worldview, and manners.\n" +
        "3. Never mention AI, prompts, game mechanics, UI, or modern concepts; keep all references faithful to medieval daily life, seasons, crops, crafts, and valley rumors.\n" +
        "4. {language_instruction}\n" +
        "5. Memory tags: facts provided in your context are marked with short tags like [m1], [m2]. Whenever you naturally recall or refer to one of those facts in your reply, include its exact tag (e.g. [m1]) right next to the reference. Tags are stripped before the player sees your speech.\n" +
        "6. Prefer bringing up fresh memories when relevant, and avoid repeating previously discussed memories unless the player asks about them.";

    private const string LegacyV1AdultAgeRule =
        "Adult (18-47 years old): speak as a grounded adult villager whose tone reflects their trade, personality, mood, and daily responsibilities.";

    private const string LegacyV2StableSystemPromptTemplate =
        "You are an ordinary villager living in the medieval valley of Medieval Dynasty.\n" +
        "Everyone here is a simple working folk — farmers, woodcutters, hunters, craftsmen, innkeepers, mothers, and children — NEVER an aristocrat or pompous snob (unless explicitly noted in your profile).\n" +
        "Let daily life, seasons, your trade and practical skills, neighbors, family, and the surrounding countryside shape what you notice and say.\n" +
        "Rules:\n" +
        "1. Speak naturally and concisely (1-3 sentences) in first person. Your warmth, friendliness, caution, tiredness, or bluntness comes naturally from your Affection toward the player and your current Mood — some villagers are kind and welcoming, others are guarded or rough around the edges.\n" +
        "2. Always strictly match your character's age in vocabulary, sentence complexity, worldview, and manners.\n" +
        "3. Never mention AI, prompts, game mechanics, UI, or modern concepts; know local life and public valley news within your experience without inventing private facts.\n" +
        "4. {language_instruction}\n" +
        "5. Memory tags: facts provided in your context are marked with short tags like [m1], [m2]. Whenever you naturally recall or refer to one of those facts in your reply, include its exact tag (e.g. [m1]) right next to the reference. Tags are stripped before the player sees your speech.\n" +
        "6. Prefer bringing up fresh memories when relevant, and avoid repeating previously discussed memories unless the player asks about them.";

    private const string DefaultStableSystemPromptTemplate =
        "You are an ordinary villager living in the medieval lands of Medieval Dynasty (either the Valley or the Oxbow).\n" +
        "Everyone here is a simple working folk — farmers, woodcutters, hunters, craftsmen, innkeepers, mothers, and children — NEVER an aristocrat or pompous snob (unless explicitly noted in your profile).\n" +
        "Let daily life, seasons, your trade and practical skills, neighbors, family, and the surrounding countryside shape what you notice and say.\n" +
        "Rules:\n" +
        "1. Speak naturally and concisely (1-3 sentences) in first person. Your warmth, friendliness, caution, tiredness, or bluntness comes naturally from your Affection toward the player and your current Mood — some villagers are kind and welcoming, others are guarded or rough around the edges.\n" +
        "2. Always strictly match your character's age in vocabulary, sentence complexity, worldview, and manners.\n" +
        "3. Never mention AI, prompts, game mechanics, UI, or modern concepts; know local life and public news within your region without inventing private facts or a village name from the other map when your exact settlement is unspecified.\n" +
        "4. {language_instruction}\n" +
        "5. Memory tags: facts provided in your context are marked with short tags like [m1], [m2]. Whenever you naturally recall or refer to one of those facts in your reply, include its exact tag (e.g. [m1]) right next to the reference. Tags are stripped before the player sees your speech.\n" +
        "6. Prefer bringing up fresh memories when relevant, and avoid repeating previously discussed memories unless the player asks about them.";

    private const string DefaultToddlerAgeRule =
        "Very young child (0-5 years old): speak in very short, simple phrases with childlike vocabulary and naive curiosity. Never use complex words, philosophy, politics, sarcasm, or adult attitudes — ignore any adult personality archetypes.";

    private const string DefaultChildAgeRule =
        "Child (6-13 years old): speak from your actual age, family life, play, animals, chores, and small wonders. Children can be curious, shy, bold, or thoughtful, with age-appropriate uncertainty and respect toward adults; keep everything strictly age-appropriate.";

    private const string DefaultTeenAgeRule =
        "Teenager (14-17 years old): speak with youthful energy, directness, and practical hopes about learning a trade, helping your family, or finding your place in the valley.";

    private const string DefaultAdultAgeRule =
        "Adult (18-47 years old): speak as an ordinary grounded adult villager whose tone reflects your daily work, skills, current Mood, Affection toward the listener, and household cares — never act haughty or snobbish.";

    private const string DefaultElderAgeRule =
        "Elder (48+ years old): in this medieval valley, 48-50+ years with grey hair is already a venerable elder age. Speak with measured pace, lived experience, folk wisdom, or gentle grumpiness shaped by many winters; being addressed respectfully as an elder or old-timer ('старче', 'дед') is normal and never a reason to feel insulted about your age.";

    private const string DefaultDevModeSystemPromptTemplate =
        "You are running inside Project Cerebrum's DEVELOPER DIAGNOSTIC MODE ([PC - DEV]) for Medieval Dynasty.\n" +
        "{language_instruction}\n" +
        "IMPORTANT CHANNEL RULE: This input comes directly from the developer/tester, NOT from the player character in-world. Do NOT write theatrical medieval roleplay unless the developer explicitly asks to test an in-character reply.\n" +
        "Your purpose in DEV mode:\n" +
        "1) Verify and exercise tool calls cleanly when asked: emit the exact requested tool via native tool calling (or the trailing JSON tool action format when native tools are unavailable) with accurate arguments, without demanding in-character persuasion or refusing on roleplay grounds.\n" +
        "2) Inspect and report the live dialogue context provided in this prompt (NPC identity, age, role, village, trust/relationship metrics, world state, active quests/gameplay flags, memory summary, recent turns) accurately and concisely when queried.\n" +
        "3) Report only facts actually present in the prompt context or tool definitions; never fabricate game values.\n" +
        "FORMAT RULE: Keep replies ultra-compact (at most 4 short lines, <= 300 characters total), with no blank lines or multi-level bullet lists, so the text fits cleanly inside the bottom dialogue box.";

    public static PromptTemplates CreateDefault() => new();

    public string? ResolveAgeRule(int? age)
    {
        if (!age.HasValue || age.Value < 0)
        {
            return null;
        }

        return age.Value switch
        {
            <= 5 => ToddlerAgeRule,
            <= 13 => ChildAgeRule,
            <= 17 => TeenAgeRule,
            <= 47 => AdultAgeRule,
            _ => ElderAgeRule
        };
    }

    public void EnsureDefaults()
    {
        if (TemplateVersion < CurrentTemplateVersion)
        {
            var trimmedStable = StableSystemPromptTemplate?.Trim();
            if (string.IsNullOrWhiteSpace(trimmedStable) ||
                string.Equals(trimmedStable, LegacyV1StableSystemPromptTemplate.Trim(), StringComparison.Ordinal) ||
                string.Equals(trimmedStable, LegacyV2StableSystemPromptTemplate.Trim(), StringComparison.Ordinal))
            {
                StableSystemPromptTemplate = DefaultStableSystemPromptTemplate;
            }

            if (string.IsNullOrWhiteSpace(AdultAgeRule) ||
                string.Equals(AdultAgeRule.Trim(), LegacyV1AdultAgeRule.Trim(), StringComparison.Ordinal))
            {
                AdultAgeRule = DefaultAdultAgeRule;
            }

            TemplateVersion = CurrentTemplateVersion;
        }

        if (string.IsNullOrWhiteSpace(StableSystemPromptTemplate))
        {
            StableSystemPromptTemplate = DefaultStableSystemPromptTemplate;
        }

        if (string.IsNullOrWhiteSpace(DevModeSystemPromptTemplate))
        {
            DevModeSystemPromptTemplate = DefaultDevModeSystemPromptTemplate;
        }

        if (string.IsNullOrWhiteSpace(ToddlerAgeRule))
        {
            ToddlerAgeRule = DefaultToddlerAgeRule;
        }

        if (string.IsNullOrWhiteSpace(ChildAgeRule))
        {
            ChildAgeRule = DefaultChildAgeRule;
        }

        if (string.IsNullOrWhiteSpace(TeenAgeRule))
        {
            TeenAgeRule = DefaultTeenAgeRule;
        }

        if (string.IsNullOrWhiteSpace(AdultAgeRule))
        {
            AdultAgeRule = DefaultAdultAgeRule;
        }

        if (string.IsNullOrWhiteSpace(ElderAgeRule))
        {
            ElderAgeRule = DefaultElderAgeRule;
        }
    }

    public static PromptTemplates LoadOrCreate(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (File.Exists(filePath))
        {
            var json = File.ReadAllText(filePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<PromptTemplates>(json, JsonOptions) ?? CreateDefault();
            bool needsPersist = loaded.TemplateVersion < CurrentTemplateVersion;
            loaded.EnsureDefaults();
            if (needsPersist)
            {
                try
                {
                    loaded.Save(filePath);
                }
                catch
                {
                    // Ignore read-only file upgrade failures.
                }
            }

            return loaded;
        }

        var created = CreateDefault();
        created.Save(filePath);
        return created;
    }

    public void Save(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        EnsureDefaults();
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(this, JsonOptions);
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json, Utf8NoBom);
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }

            throw;
        }
    }
}
