using System.Text.RegularExpressions;

namespace Aronia.Events;

/// <summary>
/// The shape of an event type's name and a webhook's event pattern, in one place
/// (docs/spec/10-platform.md#event-log): lower-case letters for the area, then optionally a dot and letters for the verb.
/// A webhook pattern may also be <c>prefix.*</c> or <c>*</c>.
/// </summary>
public static partial class EventPatterns
{
    /// <summary>What an event type's name or a webhook pattern may look like, for errors.</summary>
    public const string Rule = "lower-case letters, optionally followed by a dot and letters, such as form.submitted";

    [GeneratedRegex(@"^[a-z]+(\.(\*|[a-zA-Z]+))?\z")]
    private static partial Regex Pattern();

    /// <summary>Whether a webhook's event list entry is allowed: an event type, <c>prefix.*</c> or <c>*</c>.</summary>
    public static bool IsPattern(string? value) => value == "*" || (value is not null && Pattern().IsMatch(value));

    /// <summary>Whether a module event type's name is allowed: an exact event type name, without a wildcard.</summary>
    public static bool IsName(string? value) => value is not null && !value.Contains('*', StringComparison.Ordinal) && Pattern().IsMatch(value);
}
