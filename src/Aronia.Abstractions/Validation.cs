using System.Text.Json.Serialization;

namespace Aronia;

/// <summary>
/// A publish check for a content type <typeparamref name="T"/> (docs/spec/04-schema.md#validation), registered with
/// <c>cms.AddValidator&lt;TEntry, TValidator&gt;()</c>. It runs synchronously in the publish's transaction, under the
/// publish lock and without a database session, so keep it quick and make no network calls. It runs once for each
/// language the publish makes live (or once for a type without variants, with a null
/// <see cref="ValidationContext.Locale"/>), after the core's own checks of the entry have passed. A required field with
/// no value (content published before the field became required) reads as null, or a value type's default, in a member
/// that isn't nullable; a check that throws refuses the publish with an internal problem.
/// </summary>
/// <typeparam name="T">The entry type, or an interface it has.</typeparam>
public interface IValidator<T> where T : class
{
    /// <summary>
    /// Checks the values the entry is about to be published with in <see cref="ValidationContext.Locale"/>, and returns
    /// the problems found. A pointer that isn't in the entry's fields is reported on the entry itself. The host stops
    /// enumerating after 100 problems per registered check and language.
    /// </summary>
    /// <param name="value">The entry's typed values that the publish will make live.</param>
    /// <param name="context">The entry's id and the language being checked (null for a type without variants).</param>
    /// <param name="cancellationToken">The operation's cancellation token.</param>
    IEnumerable<ValidationProblem> Validate(T value, ValidationContext context, CancellationToken cancellationToken);
}

/// <summary>What a <see cref="IValidator{T}"/> gets about the entry and the language it checks.</summary>
/// <param name="EntryId">The entry's id.</param>
/// <param name="Locale">
/// The language (locale) whose values are being published; null for a type without localized fields, whose check runs
/// once for the entry.
/// </param>
/// <param name="Site">The site the entry belongs to; null for a shared entry.</param>
public sealed record ValidationContext(Guid EntryId, string? Locale, string? Site = null);

/// <summary>
/// One problem a <see cref="IValidator{T}"/> found, as an ordinary validation problem of the entry: a JSON Pointer into
/// its fields (<c>/fields/sections/0/fields/headline</c>) and a title, with an optional detail and hint.
/// </summary>
/// <param name="Pointer">A JSON Pointer into the entry's fields; one that isn't in the entry is reported on the entry itself (<c>/entry</c>).</param>
/// <param name="Title">The short message for the field, in English and Norwegian.</param>
public sealed record ValidationProblem(string Pointer, LocalizedText Title)
{
    /// <summary>A longer explanation of the problem in English, if the title isn't enough.</summary>
    public string? Detail { get; init; }

    /// <summary>What to do about the problem in English.</summary>
    public string? Hint { get; init; }
}

/// <summary>
/// A text in the languages Aronia's admin speaks, English and Norwegian: the title of a validation problem and a module
/// event type's label. A check written for one language only can pass a plain string, which is used for both.
/// </summary>
public sealed record LocalizedText
{
    /// <summary>The text in English and Norwegian Bokmal.</summary>
    [JsonConstructor]
    public LocalizedText(string En, string Nb)
    {
        this.En = En;
        this.Nb = Nb;
    }

    /// <summary>The same text in both languages.</summary>
    public LocalizedText(string text) : this(text, text)
    {
    }

    /// <summary>The text in English.</summary>
    [JsonRequired]
    public string En { get; init; }

    /// <summary>The text in Norwegian Bokmal.</summary>
    [JsonRequired]
    public string Nb { get; init; }

    /// <summary>A text written in one language only, used as it is for both.</summary>
    public static implicit operator LocalizedText(string text) => new(text);
}
