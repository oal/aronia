namespace Aronia.Forms;

/// <summary>
/// One input's posted answer: zero, one or several strings.
/// </summary>
public sealed record FormAnswer
{
    public FormAnswer()
    {
    }

    /// <summary>One value, as most inputs post.</summary>
    public FormAnswer(string? text)
    {
        Values = text is null ? [] : [text];
    }

    /// <summary>Zero, one or several values, as a list input posts.</summary>
    public FormAnswer(IReadOnlyList<string> values)
    {
        Values = values ?? [];
    }

    /// <summary>The posted values, in order.</summary>
    public IReadOnlyList<string> Values { get; init; } = [];

    /// <summary>The value when exactly one string was posted; null for none or several.</summary>
    public string? Text => Values.Count == 1 ? Values[0] : null;

    /// <summary>Whether no value holds anything but white space.</summary>
    public bool IsEmpty => Values.All(value => string.IsNullOrWhiteSpace(value));

    public static FormAnswer FromText(string? text) => new() { Values = text is null ? [] : [text] };

    public static FormAnswer FromValues(params string[] values) => new() { Values = values };

    public static implicit operator FormAnswer(string? text) => FromText(text);

    public static implicit operator FormAnswer(string[] values) => FromValues(values);
}

/// <summary>
/// What a check of an answer gets beside the input and its answer: the visitor's locale and the messages in it.
/// </summary>
public sealed record FormCheckContext
{
    public FormCheckContext()
    {
    }

    public FormCheckContext(string? locale, FormMessages? messages = null)
    {
        Locale = string.IsNullOrWhiteSpace(locale) ? FormMessages.EnglishLocale : locale;
        Messages = messages ?? FormMessages.English;
    }

    /// <summary>The visitor's locale, such as <c>nb</c> or <c>sv</c>.</summary>
    public string Locale { get; init; } = FormMessages.EnglishLocale;

    /// <summary>The messages in the visitor's language, with English as the fallback.</summary>
    public FormMessages Messages { get; init; } = FormMessages.English;
}
