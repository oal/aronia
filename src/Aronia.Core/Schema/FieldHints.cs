using System.Text;

namespace Aronia.Schema;

/// <summary>
/// A field's name and placeholder for preview hints (docs/spec/06-api.md#field-hints), resolved like the admin reads them:
/// the model's label files for the language, then the manifest's <c>[Display]</c> text, then the key made readable.
/// </summary>
internal static class FieldHints
{
    /// <summary>The label and placeholder of <paramref name="field"/> in <paramref name="language"/>; placeholder is null when none is declared.</summary>
    public static (string Label, string? Placeholder) Resolve(ContentSchema schema, IFieldSet set, FieldSchema field, string? language, string? usedIn)
    {
        IReadOnlyDictionary<string, string>? labels = null;
        if (language is not null && schema.Manifest.Labels is { } all)
        {
            all.TryGetValue(language, out labels);
        }
        var keys = Keys(set, field.Key, usedIn);
        string? placeholder = null;
        string? label = null;
        foreach (var key in keys)
        {
            if (placeholder is null && labels?.TryGetValue(key + ":placeholder", out var translated) == true && translated.Length > 0)
            {
                placeholder = translated;
            }
            if (label is null && labels?.TryGetValue(key, out var own) == true && own.Length > 0)
            {
                label = own;
            }
        }
        placeholder ??= field.Manifest.Placeholder is { Length: > 0 } declaredPlaceholder ? declaredPlaceholder : null;
        label ??= field.Manifest.Label is { Length: > 0 } declaredLabel ? declaredLabel : Humanize(field.Key);
        return (label, placeholder);
    }

    /// <summary>The translation keys of a field: <c>{type}.{field}</c>, or <c>{usedIn}.{field}</c> then <c>{object}.{field}</c> inside a plain object.</summary>
    private static IEnumerable<string> Keys(IFieldSet set, string field, string? usedIn)
    {
        switch (set)
        {
            case ContentTypeSchema type:
                yield return $"{type.Key}.{field}";
                break;
            case ObjectSchema obj:
                if (usedIn is { Length: > 0 })
                {
                    yield return $"{usedIn}.{field}";
                }
                yield return $"{obj.Name}.{field}";
                break;
        }
    }

    /// <summary>The translation-key prefix of an object field's members: <c>{type}.{field}</c> or <c>{usedIn}.{field}</c>.</summary>
    public static string? UsedIn(IFieldSet set, string? usedIn, string field) => set switch
    {
        ContentTypeSchema type => $"{type.Key}.{field}",
        ObjectSchema => usedIn is { Length: > 0 } ? $"{usedIn}.{field}" : null,
        _ => null,
    };

    /// <summary>A field key made readable as the admin shows one: camelCase words with the first capitalised (<c>publishedOn</c> → <c>Published on</c>).</summary>
    private static string Humanize(string key)
    {
        if (key.Length == 0 || !char.IsAsciiLetter(key[0]) || !key.All(static c => char.IsAsciiLetterOrDigit(c))) return key;
        var words = new List<string>();
        var word = new StringBuilder();
        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            if (word.Length > 0 && char.IsUpper(c) && (char.IsLower(key[i - 1]) || char.IsAsciiDigit(key[i - 1]) ||
                (char.IsUpper(key[i - 1]) && i + 1 < key.Length && char.IsLower(key[i + 1]))))
            {
                words.Add(word.ToString());
                word.Clear();
            }
            word.Append(c);
        }
        if (word.Length > 0) words.Add(word.ToString());
        for (var i = 1; i < words.Count; i++)
        {
            if (!(words[i].Length >= 2 && words[i].All(static c => c is >= 'A' and <= 'Z' || char.IsAsciiDigit(c))))
            {
                words[i] = words[i].ToLowerInvariant();
            }
        }
        if (words.Count > 0) words[0] = char.ToUpperInvariant(words[0][0]) + words[0][1..];
        return string.Join(' ', words);
    }
}
