using System.Collections;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Aronia;

/// <summary>
/// A reference to one entry. <typeparamref name="T"/> is a content type or an interface (<c>Ref&lt;IPage&gt;</c>);
/// <c>Ref&lt;IEntry&gt;</c> accepts any entry. The domain core checks the target's type when the value is saved.
/// </summary>
public sealed class Ref<T> : IEquatable<Ref<T>>, IEntryReference where T : IEntry
{
    public Ref(Guid id) => Id = id;

    /// <summary>The target entry's id.</summary>
    public Guid Id { get; }

    public static implicit operator Ref<T>(Guid id) => new(id);

    public bool Equals(Ref<T>? other) => other is not null && other.Id == Id;

    public override bool Equals(object? obj) => obj is Ref<T> other && Equals(other);

    public override int GetHashCode() => Id.GetHashCode();

    public override string ToString() => Id.ToString();
}

/// <summary>An ordered list of references. Empty lists are <c>[]</c>, never null.</summary>
[CollectionBuilder(typeof(Refs), nameof(Refs.Create))]
public sealed class Refs<T> : IReadOnlyList<Ref<T>>, IEquatable<Refs<T>> where T : IEntry
{
    private readonly Ref<T>[] _items;

    internal Refs(Ref<T>[] items) => _items = items;

    public static Refs<T> Empty { get; } = new([]);

    public Ref<T> this[int index] => _items[index];

    public int Count => _items.Length;

    public IEnumerator<Ref<T>> GetEnumerator() => ((IEnumerable<Ref<T>>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();

    public bool Equals(Refs<T>? other) => other is not null && _items.AsSpan().SequenceEqual(other._items);

    public override bool Equals(object? obj) => obj is Refs<T> other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var item in _items)
        {
            hash.Add(item);
        }
        return hash.ToHashCode();
    }
}

/// <summary>Builds <see cref="Refs{T}"/> from collection expressions.</summary>
public static class Refs
{
    public static Refs<T> Create<T>(ReadOnlySpan<Ref<T>> items) where T : IEntry =>
        items.IsEmpty ? Refs<T>.Empty : new Refs<T>(items.ToArray());
}

/// <summary>
/// A reference to an asset entry (<c>Asset&lt;Image&gt;</c>, or an asset interface such as <c>Asset&lt;IImage&gt;</c>).
/// The Query API returns it as an asset stub.
/// </summary>
public sealed class Asset<T> : IEquatable<Asset<T>>, IEntryReference where T : IAsset
{
    public Asset(Guid id) => Id = id;

    /// <summary>The asset entry's id.</summary>
    public Guid Id { get; }

    public static implicit operator Asset<T>(Guid id) => new(id);

    public bool Equals(Asset<T>? other) => other is not null && other.Id == Id;

    public override bool Equals(object? obj) => obj is Asset<T> other && Equals(other);

    public override int GetHashCode() => Id.GetHashCode();

    public override string ToString() => Id.ToString();
}

/// <summary>Whether a <see cref="Link"/> points to an entry or to a URL.</summary>
public enum LinkKind
{
    /// <summary>A reference to an entry, resolved to its current URL when read, so it survives moves and renames.</summary>
    Internal,

    /// <summary>A URL with a safe scheme (<c>https</c>, <c>http</c>, <c>mailto</c>, <c>tel</c>) or a relative path.</summary>
    External,
}

/// <summary>
/// A link: an internal reference to an entry (with an optional anchor and query), or an external URL. Menus, calls to
/// action and rich-text links all use it, so internal links survive moves and renames.
/// </summary>
public sealed record Link
{
    private Link(LinkKind kind, Guid? entryId, string? anchor, string? query, string? href)
    {
        Kind = kind;
        EntryId = entryId;
        Anchor = anchor;
        Query = query;
        Href = href;
    }

    public LinkKind Kind { get; }

    /// <summary>The target entry of an internal link.</summary>
    public Guid? EntryId { get; }

    /// <summary>An internal link's fragment, without <c>#</c>.</summary>
    public string? Anchor { get; }

    /// <summary>An internal link's query string, without <c>?</c>.</summary>
    public string? Query { get; }

    /// <summary>An external link's URL.</summary>
    public string? Href { get; }

    public static Link Internal(Guid entryId, string? anchor = null, string? query = null) => new(LinkKind.Internal, entryId, anchor, query, null);

    public static Link External(string href)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(href);
        return new Link(LinkKind.External, null, null, null, href);
    }
}

/// <summary>
/// One component in a component field: an embedded instance of a component type with its own fields, or a reference
/// to a shared (standalone) component entry. Every component has a key that stays the same for its whole life,
/// across reorders and versions; the domain core assigns one when a component without a key is saved.
/// </summary>
public sealed class Component<T> : IEquatable<Component<T>>, IComponentValue where T : IComponent
{
    /// <summary>An embedded component.</summary>
    public Component(T value, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
        Key = key;
    }

    private Component(Type sharedType, Guid entryId, string? key)
    {
        SharedType = sharedType;
        SharedEntryId = entryId;
        Key = key;
    }

    /// <summary>A reference to a shared entry of a standalone component type.</summary>
    public static Component<T> Shared<TShared>(Guid entryId, string? key = null) where TShared : T => new(typeof(TShared), entryId, key);

    /// <summary>Used by generated serializers.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static Component<T> FromShared(Type sharedType, Guid entryId, string? key) => new(sharedType, entryId, key);

    /// <summary>The component's key, or null for one that hasn't been saved yet.</summary>
    public string? Key { get; }

    /// <summary>The embedded component; null for a shared one.</summary>
    public T? Value { get; }

    /// <summary>The shared entry a shared component refers to.</summary>
    public Guid? SharedEntryId { get; }

    /// <summary>The component type of the shared entry.</summary>
    public Type? SharedType { get; }

    public bool IsShared => SharedEntryId is not null;

    object? IComponentValue.Instance => Value;

    public bool Equals(Component<T>? other) =>
        other is not null && other.Key == Key && other.SharedEntryId == SharedEntryId && other.SharedType == SharedType &&
        EqualityComparer<T?>.Default.Equals(other.Value, Value);

    public override bool Equals(object? obj) => obj is Component<T> other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Key, SharedEntryId, Value);
}

/// <summary>An ordered list of components. Empty lists are <c>[]</c>, never null.</summary>
[CollectionBuilder(typeof(Components), nameof(Components.Create))]
public sealed class Components<T> : IReadOnlyList<Component<T>>, IEquatable<Components<T>> where T : IComponent
{
    private readonly Component<T>[] _items;

    internal Components(Component<T>[] items) => _items = items;

    public static Components<T> Empty { get; } = new([]);

    public Component<T> this[int index] => _items[index];

    public int Count => _items.Length;

    public IEnumerator<Component<T>> GetEnumerator() => ((IEnumerable<Component<T>>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();

    public bool Equals(Components<T>? other) => other is not null && _items.AsSpan().SequenceEqual(other._items);

    public override bool Equals(object? obj) => obj is Components<T> other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var item in _items)
        {
            hash.Add(item);
        }
        return hash.ToHashCode();
    }
}

/// <summary>Builds <see cref="Components{T}"/> from collection expressions.</summary>
public static class Components
{
    public static Components<T> Create<T>(ReadOnlySpan<Component<T>> items) where T : IComponent =>
        items.IsEmpty ? Components<T>.Empty : new Components<T>(items.ToArray());
}

/// <summary>A reference value of any target type (<see cref="Ref{T}"/>, <see cref="Asset{T}"/>), for code that writes values without knowing the type argument.</summary>
public interface IEntryReference
{
    Guid Id { get; }
}

/// <summary>A component value of any union (<see cref="Component{T}"/>), for code that writes values without knowing the type argument.</summary>
public interface IComponentValue
{
    string? Key { get; }

    /// <summary>The embedded component; null for a shared one.</summary>
    object? Instance { get; }

    Guid? SharedEntryId { get; }

    Type? SharedType { get; }
}
