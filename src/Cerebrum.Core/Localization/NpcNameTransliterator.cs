using System.Text;

namespace Cerebrum.Core.Localization;

/// <summary>
/// Transliterates Polish/Slavic and Latin Medieval Dynasty NPC names to readable Cyrillic
/// when the active language is Russian. Leaves already-Cyrillic text and non-Russian locales unchanged.
/// </summary>
public static class NpcNameTransliterator
{
    private static readonly Dictionary<string, string> KnownNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Drogomira"] = "Дрогомира",
        ["Rajner"] = "Райнер",
        ["Budziboj"] = "Будзибой",
        ["Chociemir"] = "Хоцимир",
        ["Stoislawa"] = "Стоислава",
        ["Stoisława"] = "Стоислава",
        ["Chwalimira"] = "Хвалимира",
        ["Derwan"] = "Дерван",
        ["Racimir"] = "Расимир",
        ["Alwin"] = "Альвин",
        ["Uniegost"] = "Унигост",
        ["Dobroniega"] = "Добронега",
        ["Sambor"] = "Самбор",
        ["Kestrel"] = "Кестрел",
        ["Bolebor"] = "Болебор",
        ["Ida"] = "Ида",
        ["Mirogod"] = "Мирогост",
        ["Ota"] = "Ота"
    };

    public static string ToCyrillicIfRussian(string? name, string? language)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return name ?? string.Empty;
        }

        if (!CerebrumStrings.IsRussian(language))
        {
            return name;
        }

        string trimmed = name.Trim();
        if (ContainsCyrillic(trimmed) && !ContainsLatin(trimmed))
        {
            return trimmed;
        }

        if (KnownNames.TryGetValue(trimmed, out string? exact))
        {
            return exact;
        }

        // Split multi-word names and transliterate each word independently.
        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
        {
            for (int i = 0; i < parts.Length; i++)
            {
                parts[i] = TransliterateWord(parts[i]);
            }

            return string.Join(' ', parts);
        }

        return TransliterateWord(trimmed);
    }

    private static string TransliterateWord(string word)
    {
        if (string.IsNullOrWhiteSpace(word))
        {
            return word;
        }

        if (KnownNames.TryGetValue(word, out string? known))
        {
            return known;
        }

        if (!ContainsLatin(word))
        {
            return word;
        }

        var sb = new StringBuilder(word.Length + 2);
        int i = 0;
        while (i < word.Length)
        {
            char c = word[i];
            bool isUpper = char.IsUpper(c);
            char lower = char.ToLowerInvariant(c);
            char nextLower = i + 1 < word.Length ? char.ToLowerInvariant(word[i + 1]) : '\0';
            char next2Lower = i + 2 < word.Length ? char.ToLowerInvariant(word[i + 2]) : '\0';

            // Polish trigraphs
            if (lower == 's' && nextLower == 'z' && next2Lower == 'c')
            {
                AppendWithCase(sb, "шч", isUpper);
                i += 3;
                continue;
            }

            // Polish digraphs
            if (lower == 's' && nextLower == 'z')
            {
                AppendWithCase(sb, "ш", isUpper);
                i += 2;
                continue;
            }

            if (lower == 'c' && nextLower == 'z')
            {
                AppendWithCase(sb, "ч", isUpper);
                i += 2;
                continue;
            }

            if (lower == 'r' && nextLower == 'z')
            {
                AppendWithCase(sb, "ж", isUpper);
                i += 2;
                continue;
            }

            if (lower == 'c' && nextLower == 'h')
            {
                AppendWithCase(sb, "х", isUpper);
                i += 2;
                continue;
            }

            if (lower == 'd' && nextLower == 'z')
            {
                AppendWithCase(sb, "дз", isUpper);
                i += 2;
                continue;
            }

            if (lower == 'd' && (nextLower == 'ż' || nextLower == 'ź'))
            {
                AppendWithCase(sb, "дж", isUpper);
                i += 2;
                continue;
            }

            if (lower == 'c' && nextLower == 'i' && IsVowel(next2Lower))
            {
                AppendWithCase(sb, "ци", isUpper);
                i += 2;
                continue;
            }

            if (lower == 'i' && nextLower == 'e' && i > 0 && IsConsonant(char.ToLowerInvariant(word[i - 1])))
            {
                AppendWithCase(sb, "е", isUpper);
                i += 2;
                continue;
            }

            string mapped = lower switch
            {
                'a' or 'à' or 'á' or 'â' or 'ã' or 'ä' or 'å' => "а",
                'ą' => "он",
                'b' => "б",
                'c' => "ц",
                'ć' => "чь",
                'd' => "д",
                'e' or 'è' or 'é' or 'ê' or 'ë' => "е",
                'ę' => "ен",
                'f' => "ф",
                'g' => "г",
                'h' => "х",
                'i' or 'ì' or 'í' or 'î' or 'ï' => "и",
                'j' => "й",
                'k' => "к",
                'l' or 'ł' => "л",
                'm' => "м",
                'n' => "н",
                'ń' => "нь",
                'o' or 'ò' or 'ó' or 'ô' or 'õ' or 'ö' => "о",
                'p' => "п",
                'q' => "к",
                'r' => "р",
                's' => "с",
                'ś' => "сь",
                't' => "т",
                'u' or 'ù' or 'ú' or 'û' or 'ü' => "у",
                'v' or 'w' => "в",
                'x' => "кс",
                'y' or 'ý' or 'ÿ' => "ы",
                'z' => "з",
                'ź' or 'ż' => "ж",
                _ => c.ToString()
            };

            AppendWithCase(sb, mapped, isUpper);
            i++;
        }

        return sb.ToString();
    }

    private static void AppendWithCase(StringBuilder sb, string cyrillic, bool upperFirst)
    {
        if (!upperFirst || cyrillic.Length == 0)
        {
            sb.Append(cyrillic);
            return;
        }

        sb.Append(char.ToUpperInvariant(cyrillic[0]));
        if (cyrillic.Length > 1)
        {
            sb.Append(cyrillic[1..]);
        }
    }

    private static bool ContainsCyrillic(string text)
    {
        foreach (char ch in text)
        {
            if (ch is >= '\u0400' and <= '\u04FF')
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsLatin(string text)
    {
        foreach (char ch in text)
        {
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '\u00C0' and <= '\u024F')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVowel(char c) =>
        c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'ą' or 'ę' or 'ó';

    private static bool IsConsonant(char c) =>
        char.IsLetter(c) && !IsVowel(c);
}
