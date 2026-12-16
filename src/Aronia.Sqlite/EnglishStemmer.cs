namespace Aronia.Sqlite;

/// <summary>
/// The Snowball project's English stemmer (Porter2), which Postgres's <c>english</c> configuration uses: "riding" and
/// "rides" are both "ride". SQLite's own <c>porter</c> tokenizer is the older algorithm, and only the index can use it; the
/// rank, a snippet's marks, a preview stack's drafts and <c>match</c> need the same stems outside it.
/// </summary>
internal static class EnglishStemmer
{
    private static readonly Dictionary<string, string> Whole = new(StringComparer.Ordinal)
    {
        ["skis"] = "ski", ["skies"] = "sky", ["dying"] = "die", ["lying"] = "lie", ["tying"] = "tie", ["idly"] = "idl", ["gently"] = "gentl", ["ugly"] = "ugli",
        ["early"] = "earli", ["only"] = "onli", ["singly"] = "singl", ["sky"] = "sky", ["news"] = "news", ["howe"] = "howe", ["atlas"] = "atlas", ["cosmos"] = "cosmos",
        ["bias"] = "bias", ["andes"] = "andes",
    };

    private static readonly HashSet<string> WholeWithoutPlural = new(StringComparer.Ordinal)
    {
        "inning", "outing", "canning", "herring", "earring", "proceed", "exceed", "succeed",
    };

    /// <summary>Endings with what replaces them, the longest of a list that fits being the one that counts.</summary>
    private static readonly (string Ending, string By)[] Second =
    [
        ("ational", "ate"), ("ization", "ize"), ("fulness", "ful"), ("ousness", "ous"), ("iveness", "ive"), ("tional", "tion"), ("biliti", "ble"), ("lessli", "less"),
        ("entli", "ent"), ("ation", "ate"), ("alism", "al"), ("aliti", "al"), ("ousli", "ous"), ("iviti", "ive"), ("fulli", "ful"), ("enci", "ence"), ("anci", "ance"),
        ("abli", "able"), ("izer", "ize"), ("ator", "ate"), ("alli", "al"), ("bli", "ble"), ("ogi", "og"), ("li", ""),
    ];

    private static readonly (string Ending, string By)[] Third =
    [
        ("ational", "ate"), ("tional", "tion"), ("alize", "al"), ("icate", "ic"), ("iciti", "ic"), ("ative", ""), ("ical", "ic"), ("ness", ""), ("ful", ""),
    ];

    private static readonly string[] Fourth =
        ["ement", "ance", "ence", "able", "ible", "ment", "ant", "ent", "ism", "ate", "iti", "ous", "ive", "ize", "ion", "al", "er", "ic"];

    /// <summary>The stem of a lowercase word.</summary>
    public static string Stem(string word)
    {
        if (word.Length <= 2)
        {
            return word;
        }
        if (Whole.TryGetValue(word, out var known))
        {
            return known;
        }
        // A 'y' that is a consonant (first, or after a vowel) is written 'Y' meanwhile.
        var chars = word.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] == 'y' && (i == 0 || IsVowel(chars[i - 1])))
            {
                chars[i] = 'Y';
            }
        }
        var w = new string(chars);
        var first = w.StartsWith("gener", StringComparison.Ordinal) || w.StartsWith("arsen", StringComparison.Ordinal) ? 5 : w.StartsWith("commun", StringComparison.Ordinal) ? 6 : Region(w, 0);
        var second = Region(w, first);

        w = Plural(w);
        if (WholeWithoutPlural.Contains(w))
        {
            return w;
        }
        w = Past(w, first);
        if (w.Length > 2 && w[^1] is 'y' or 'Y' && !IsVowel(w[^2]))
        {
            w = w[..^1] + "i";
        }
        foreach (var (ending, by) in Second)
        {
            if (w.EndsWith(ending, StringComparison.Ordinal))
            {
                if (w.Length - ending.Length >= first && (ending != "ogi" || Before(w, ending) == 'l') && (ending != "li" || "cdeghkmnrt".Contains(Before(w, ending), StringComparison.Ordinal)))
                {
                    w = w[..^ending.Length] + by;
                }
                break;
            }
        }
        foreach (var (ending, by) in Third)
        {
            if (w.EndsWith(ending, StringComparison.Ordinal))
            {
                if (w.Length - ending.Length >= (ending == "ative" ? second : first))
                {
                    w = w[..^ending.Length] + by;
                }
                break;
            }
        }
        foreach (var ending in Fourth)
        {
            if (w.EndsWith(ending, StringComparison.Ordinal))
            {
                if (w.Length - ending.Length >= second && (ending != "ion" || Before(w, ending) is 's' or 't'))
                {
                    w = w[..^ending.Length];
                }
                break;
            }
        }
        if (w[^1] == 'e' && (w.Length - 1 >= second || (w.Length - 1 >= first && !EndsShort(w[..^1]))) || (w.EndsWith("ll", StringComparison.Ordinal) && w.Length - 1 >= second))
        {
            w = w[..^1];
        }
        return w.Replace('Y', 'y');
    }

    private static char Before(string word, string ending) => word.Length > ending.Length ? word[^(ending.Length + 1)] : ' ';

    private static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y';

    /// <summary>Where the part after the first consonant that follows a vowel begins, from <paramref name="from"/> on.</summary>
    private static int Region(string word, int from)
    {
        for (var i = from + 1; i < word.Length; i++)
        {
            if (!IsVowel(word[i]) && IsVowel(word[i - 1]))
            {
                return i + 1;
            }
        }
        return word.Length;
    }

    private static bool HasVowel(ReadOnlySpan<char> text) => text.IndexOfAny("aeiouy") >= 0;

    private static bool EndsShort(string word) => word.Length == 2 ? IsVowel(word[0]) && !IsVowel(word[1])
        : word.Length > 2 && !IsVowel(word[^1]) && word[^1] is not ('w' or 'x' or 'Y') && IsVowel(word[^2]) && !IsVowel(word[^3]);

    private static string Plural(string w) =>
        w.EndsWith("sses", StringComparison.Ordinal) ? w[..^2]
        : w.EndsWith("ied", StringComparison.Ordinal) || w.EndsWith("ies", StringComparison.Ordinal) ? w.Length > 4 ? w[..^2] : w[..^1]
        : w.EndsWith("us", StringComparison.Ordinal) || w.EndsWith("ss", StringComparison.Ordinal) ? w
        : w[^1] == 's' && HasVowel(w.AsSpan(0, w.Length - 2)) ? w[..^1]
        : w;

    private static string Past(string w, int first)
    {
        foreach (var ending in (string[])["eedly", "eed"])
        {
            if (w.EndsWith(ending, StringComparison.Ordinal))
            {
                return w.Length - ending.Length >= first ? w[..^ending.Length] + "ee" : w;
            }
        }
        foreach (var ending in (string[])["ingly", "edly", "ing", "ed"])
        {
            if (!w.EndsWith(ending, StringComparison.Ordinal))
            {
                continue;
            }
            if (!HasVowel(w.AsSpan(0, w.Length - ending.Length)))
            {
                return w;
            }
            var stem = w[..^ending.Length];
            return stem.EndsWith("at", StringComparison.Ordinal) || stem.EndsWith("bl", StringComparison.Ordinal) || stem.EndsWith("iz", StringComparison.Ordinal) ? stem + "e"
                // "hopping" is "hop", but "adding" is "add".
                : stem.Length > 1 && stem[^1] == stem[^2] && "bdfgmnprt".Contains(stem[^1], StringComparison.Ordinal) ? stem.Length == 3 && stem[0] is 'a' or 'e' or 'o' ? stem : stem[..^1]
                : stem.Length <= first && EndsShort(stem) ? stem + "e"
                : stem;
        }
        return w;
    }
}
