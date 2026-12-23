using System.Collections;

namespace Aronia.Problems;

/// <summary>
/// Errors as they are found: the first <see cref="Most"/> are kept, enough to mend an input by, and the rest are only counted, so
/// that a refusal's size doesn't follow its input's.
/// </summary>
public sealed class ProblemErrors : IReadOnlyList<ProblemError>
{
    /// <summary>The most errors one problem lists.</summary>
    public const int Most = 100;

    private readonly List<ProblemError> _listed = [];

    /// <summary>How many there were, listed or not.</summary>
    public int Total { get; private set; }

    public int Count => _listed.Count;

    /// <summary>Whether the next error is only counted, so needs no message.</summary>
    public bool IsFull => _listed.Count == Most;

    /// <summary>What a refusal's text says when it doesn't list them all; empty when it does.</summary>
    public string More => Total > Count ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $" The first {Count} of {Total} errors are listed.") : "";

    public ProblemError this[int index] => _listed[index];

    public static ProblemErrors Of(IEnumerable<ProblemError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var result = new ProblemErrors();
        foreach (var error in errors)
        {
            result.Add(error);
        }
        return result;
    }

    public void Add(ProblemError error)
    {
        Total++;
        if (!IsFull)
        {
            _listed.Add(error);
        }
    }

    /// <summary>Puts the errors from <paramref name="from"/> on under a pointer's segment: what was wrong inside a value is now said of where the value is.</summary>
    internal void Under(string segment, int from = 0)
    {
        for (var i = from; i < _listed.Count; i++)
        {
            _listed[i] = _listed[i] with { Pointer = "/" + segment + _listed[i].Pointer };
        }
    }

    public IEnumerator<ProblemError> GetEnumerator() => _listed.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
