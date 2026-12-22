using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Aronia.Content;

/// <summary>
/// Matches values against a model's <c>[Pattern]</c>s, with a limit on the clock: the pattern is the developer's, the text
/// anyone's who may write a draft, and .NET's engine can take exponential time. A paused thread passes the limit too, so a
/// match that ran out of time is tried once more with a longer one, and only the second refuses the value. One is shared by
/// everything an operation checks (<see cref="Operations.OperationContext.Patterns"/>), and a pattern's second tries get about
/// <see cref="Retry"/> together: many slow values cost a <see cref="First"/> each, however many there are, and at most twice
/// <see cref="Retry"/> on top for each slow pattern. A slow pattern takes nothing from another's second tries.
/// </summary>
/// <remarks>
/// Not <see cref="RegexOptions.NonBacktracking"/>: it builds its automaton from the texts it meets and keeps it as long as
/// the <see cref="Regex"/> lives, so one text can cost gigabytes. The backtracking engine keeps nothing of a text, and the
/// static <see cref="Regex"/> methods keep the last few patterns parsed.
/// </remarks>
internal sealed class PatternCheck
{
    internal static readonly TimeSpan First = TimeSpan.FromMilliseconds(250);

    internal static readonly TimeSpan Retry = TimeSpan.FromSeconds(1);

    private readonly Dictionary<string, TimeSpan> _retried = new(StringComparer.Ordinal);

    private TimeSpan _explained;

    /// <summary>Whether a text matches a pattern, or null when that took too long to say.</summary>
    public bool? Matches(string pattern, string text) => Matches(pattern, limit => Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, limit));

    /// <summary>
    /// Whether a text that was refused matches another pattern, which only says more in the refusal: one try, false when it took too
    /// long, and no more of them once they have taken <see cref="First"/> together. It takes nothing from the second tries.
    /// </summary>
    public bool Explains(string pattern, string text) => Explains(limit => Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, limit));

    /// <summary><see cref="Explains(string, string)"/> over any matcher, as <see cref="Matches(string, Func{TimeSpan, bool})"/>.</summary>
    internal bool Explains(Func<TimeSpan, bool> match)
    {
        if (_explained >= First)
        {
            return false;
        }
        var started = Stopwatch.GetTimestamp();
        try
        {
            var matches = match(First);
            _explained += Stopwatch.GetElapsedTime(started);
            return matches;
        }
        catch (RegexMatchTimeoutException)
        {
            _explained = First;
            return false;
        }
    }

    /// <summary><see cref="Matches(string, string)"/> over any matcher that throws <see cref="RegexMatchTimeoutException"/> past the limit it is given.</summary>
    internal bool? Matches(string pattern, Func<TimeSpan, bool> match)
    {
        var retried = _retried.GetValueOrDefault(pattern);
        try
        {
            return match(First);
        }
        catch (RegexMatchTimeoutException) when (retried < Retry)
        {
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        var started = Stopwatch.GetTimestamp();
        try
        {
            var matches = match(Retry);
            _retried[pattern] = retried + Stopwatch.GetElapsedTime(started);
            return matches;
        }
        catch (RegexMatchTimeoutException)
        {
            _retried[pattern] = Retry;
            return null;
        }
    }
}
