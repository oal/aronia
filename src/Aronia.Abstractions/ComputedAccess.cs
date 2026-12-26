using System.ComponentModel;
using System.Runtime.ExceptionServices;

namespace Aronia.Serialization;

/// <summary>
/// Which computed values of an instance its reader isn't admitted to. The model generator keeps one in every type with a <c>partial</c>
/// <see cref="ComputedAttribute"/> property and asks it in the getter. An instance the code makes itself hides nothing. It goes along
/// with <c>with</c>, and never takes part in the entry's equality: any two are equal.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct ComputedAccess(IReadOnlyCollection<string> hidden) : IEquatable<ComputedAccess>
{
    private readonly IReadOnlyCollection<string>? _hidden = hidden;

    /// <summary>Whether the reader the instance was read for doesn't get the computed value with this key.</summary>
    public bool Hides(string key) => _hidden is not null && _hidden.Contains(key, StringComparer.Ordinal);

    public bool Equals(ComputedAccess other) => true;

    public override bool Equals(object? obj) => obj is ComputedAccess;

    public override int GetHashCode() => 0;

    public static bool operator ==(ComputedAccess left, ComputedAccess right) => left.Equals(right);

    public static bool operator !=(ComputedAccess left, ComputedAccess right) => !left.Equals(right);
}

/// <summary>A model type whose <c>partial</c> computed properties the generator wrote: a read says which of them its reader doesn't get.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IComputedAccess
{
    void Restrict(ComputedAccess access);
}

/// <summary>
/// Which computed getters of an instance threw. The model generator evaluates each on its own and passes what one threw here, so that
/// whoever gets the exception can name the fields. Nothing is done while none throws.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ComputedFailure
{
    private const string FieldsKey = "Aronia.ComputedFields";

    /// <summary>Records that the getter of <paramref name="field"/> threw, and returns the exception that is thrown in the end: the first.</summary>
    public static Exception Add(Exception? first, Exception next, string field)
    {
        var failure = first ?? next;
        if (!failure.Data.IsReadOnly)
        {
            // A getter may throw one exception instance again and again, so the first field starts the list anew.
            failure.Data[FieldsKey] = first is null ? field : $"{failure.Data[FieldsKey]},{field}";
        }
        return failure;
    }

    /// <summary>Throws it with the stack trace it has.</summary>
    public static void Throw(Exception failure) => ExceptionDispatchInfo.Capture(failure).Throw();

    /// <summary>The keys of the computed fields whose getters threw it; empty when it came from elsewhere.</summary>
    public static IReadOnlyList<string> Fields(Exception failure) => failure.Data[FieldsKey] is string fields ? fields.Split(',') : [];
}
