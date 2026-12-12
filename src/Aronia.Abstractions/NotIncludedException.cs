namespace Aronia;

/// <summary>
/// Thrown when code reads <see cref="Ref{T}.Entry"/> of a reference the read didn't include. It is a mistake in the code
/// that reads, never a state of the content: the message names the include to add. A reference that was included and
/// whose target isn't live has a null entry instead.
/// </summary>
public sealed class NotIncludedException : InvalidOperationException
{
    public NotIncludedException(string message, IReadOnlyList<string> path)
        : base(message) => Path = path;

    /// <summary>The include that is missing, as property names from the entry or component it belongs to: <c>["Author", "Company"]</c>.</summary>
    public IReadOnlyList<string> Path { get; }
}
