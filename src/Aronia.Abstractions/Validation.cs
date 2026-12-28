namespace Aronia;

/// <summary>
/// A publish check for a content type <typeparamref name="T"/> (docs/spec/04-schema.md#validation), registered with
/// <c>cms.AddValidator&lt;TEntry, TValidator&gt;()</c>. It runs synchronously, without a database session, once for each
/// language the publish makes live, after the core's own checks of the entry have passed. A check that throws refuses the
/// publish with an internal problem.
/// </summary>
/// <typeparam name="T">The entry type, or an interface it has.</typeparam>
public interface IValidator<T> where T : class
{
    /// <summary>
    /// Checks the values the entry is about to be published with in <see cref="ValidationContext.Locale"/>, and returns
    /// the problems found. A pointer that isn't in the entry's fields is reported on the entry itself.
    /// </summary>
    IEnumerable<ValidationProblem> Validate(T value, ValidationContext context);
}

/// <summary>What a <see cref="IValidator{T}"/> gets about the entry and the language it checks.</summary>
/// <param name="EntryId">The entry's id.</param>
/// <param name="Locale">The language (locale) whose values are being published.</param>
public sealed record ValidationContext(Guid EntryId, string Locale);

/// <summary>
/// One problem a <see cref="IValidator{T}"/> found, as an ordinary validation problem of the entry: a JSON Pointer into
/// its fields (<c>/fields/sections/0/fields/headline</c>) and a title, with an optional detail and hint.
/// </summary>
/// <param name="Pointer">A JSON Pointer into the entry's fields; one that isn't in the entry is reported on the entry itself (<c>/entry</c>).</param>
/// <param name="Title">The short message for the field, in English and Norwegian.</param>
public sealed record ValidationProblem(string Pointer, LocalizedText Title)
{
    /// <summary>A longer explanation of the problem, if the title isn't enough.</summary>
    public LocalizedText? Detail { get; init; }

    /// <summary>What to do about the problem.</summary>
    public LocalizedText? Hint { get; init; }
}

/// <summary>
/// A text for people in the languages Aronia's admin speaks, English and Norwegian (the shape module event types use for
/// their labels). A check written for one language only can pass a plain string, which is used for both.
/// </summary>
/// <param name="En">The text in English.</param>
/// <param name="Nb">The text in Norwegian Bokmal.</param>
public sealed record LocalizedText(string En, string Nb)
{
    /// <summary>The same text in both languages.</summary>
    public LocalizedText(string text) : this(text, text)
    {
    }

    /// <summary>A text written in one language only, used as it is for both.</summary>
    public static implicit operator LocalizedText(string text) => new(text);

    /// <summary>The text for a language: Norwegian for <c>nb</c>, <c>no</c> and <c>nn</c> (any region), English for the rest.</summary>
    public string In(string? language) =>
        language is not null && language.Split('-')[0].ToLowerInvariant() is "nb" or "no" or "nn" ? Nb : En;
}
