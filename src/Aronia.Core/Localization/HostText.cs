using System.Globalization;
using System.Resources;
using Aronia.Operations.Users;

namespace Aronia.Localization;

/// <summary>
/// The host's own text (docs/spec/13-admin.md#the-admins-own-text): its sign-in, consent, device, invitation, recovery
/// and step-up pages, the problems they show, and its emails, in each of <see cref="UiLanguages.All"/>. The texts are
/// .NET resources (<c>HostText.resx</c>, English, and <c>HostText.{language}.resx</c>), keyed by name; placeholders are
/// composite-format ones (<c>{0}</c>). A key missing in a language falls back to English.
/// </summary>
public static class HostText
{
    private static readonly ResourceManager Resources = new("Aronia.Localization.HostText", typeof(HostText).Assembly);

    /// <summary>The culture a language's text and dates are written in (<c>en</c>, <c>nb</c>, <c>da</c>, <c>sv</c>, <c>de</c> or <c>fr</c>; anything else is English).</summary>
    public static CultureInfo Culture(string? language) =>
        CultureInfo.GetCultureInfo(language is not null && UiLanguages.All.Contains(language) ? language : UiLanguages.Default);

    /// <summary>A text in a language; throws for a key no catalog has (a bug, which the tests catch).</summary>
    public static string Get(string key, string? language) =>
        Resources.GetString(key, Culture(language)) ?? throw new KeyNotFoundException($"The host's text has no '{key}'.");

    /// <summary>A text in a language, or null when no catalog has the key.</summary>
    public static string? Find(string key, string? language) => Resources.GetString(key, Culture(language));

    /// <summary>A text in a language with its placeholders filled in (numbers and dates in the language's culture).</summary>
    public static string Format(string key, string? language, params object?[] args) => string.Format(Culture(language), Get(key, language), args);

    /// <summary>A moment as the language writes it in the host's text: <c>2026-12-05 14:00 UTC</c>, <c>05.12.2026 kl. 14:00 UTC</c>.</summary>
    public static string DateTime(DateTimeOffset at, string? language) => at.UtcDateTime.ToString(Get("Format.DateTime", language), Culture(language));

    /// <summary>Alternatives as the language lists them: <c>a, b or c</c>.</summary>
    public static string Or(IReadOnlyList<string> items, string? language) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => Format("List.Or", language, string.Join(", ", items.Take(items.Count - 1)), items[^1]),
    };
}

/// <summary>
/// A message in the host's text, kept as its key and arguments so a page can show it in the person's language; its
/// English text is what logs and the API see.
/// </summary>
public sealed class HostMessage(string key, params object?[] args)
{
    public string Key { get; } = key;

    public IReadOnlyList<object?> Args { get; } = args;

    /// <summary>The message in a language; an argument that is itself a <see cref="HostMessage"/> is written in it too.</summary>
    public string In(string? language) =>
        HostText.Format(Key, language, [.. Args.Select(a => a is HostMessage inner ? inner.In(language) : a)]);

    public override string ToString() => In(UiLanguages.Default);
}
