using System.ComponentModel;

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
