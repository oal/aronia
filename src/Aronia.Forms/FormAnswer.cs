namespace Aronia.Forms;

/// <summary>
/// One input's posted answer: zero, one or several strings. Equality compares the values in order.
/// </summary>
public sealed class FormAnswer : IEquatable<FormAnswer>
{
    /// <summary>The answer with the posted values, in order.</summary>
    public FormAnswer(IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        Values = [.. values];
    }

    /// <summary>The posted values, in order.</summary>
    public IReadOnlyList<string> Values { get; }

    /// <summary>The value when exactly one string was posted; null for none or several.</summary>
    public string? Text => Values.Count == 1 ? Values[0] : null;

    /// <summary>Whether no value holds anything but white space.</summary>
    public bool IsEmpty => Values.All(value => string.IsNullOrWhiteSpace(value));

    /// <summary>
    /// Whether a checkbox answer is ticked: <c>true</c> for <c>true</c> or <c>on</c>, <c>false</c> for nothing posted,
    /// an empty value or <c>false</c>, and null for anything else.
    /// </summary>
    public bool? IsChecked
    {
        get
        {
            if (Values.Count == 0)
            {
                return false;
            }
            if (Values.Count > 1)
            {
                return null;
            }
            var value = Values[0];
            if (string.IsNullOrWhiteSpace(value) || value == "false")
            {
                return false;
            }
            return value is "true" or "on" ? true : null;
        }
    }

    /// <summary>The answer with one text, or with no values for null.</summary>
    public static FormAnswer FromText(string? text) => new(text is null ? [] : [text]);

    public bool Equals(FormAnswer? other) =>
        other is not null && Values.SequenceEqual(other.Values, StringComparer.Ordinal);

    public override bool Equals(object? obj) => obj is FormAnswer other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var value in Values)
        {
            hash.Add(value, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }
}

/// <summary>
/// What a check of an answer gets beside the input and its answer: the visitor's locale and the messages in it.
/// It always has messages.
/// </summary>
public sealed record FormCheckContext
{
    public FormCheckContext(string? locale, FormMessages messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        Locale = string.IsNullOrWhiteSpace(locale) ? FormMessages.EnglishLocale : locale;
        Messages = messages;
    }

    /// <summary>The visitor's locale, such as <c>nb</c> or <c>sv</c>.</summary>
    public string Locale { get; init; }

    /// <summary>The messages in the visitor's language, with English as the fallback.</summary>
    public FormMessages Messages { get; init; }
}
