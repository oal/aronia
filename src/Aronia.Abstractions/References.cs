using System.Collections;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Aronia;

/// <summary>
/// A reference to one entry. <typeparamref name="T"/> is a content type or an interface (<c>Ref&lt;IPage&gt;</c>);
/// <c>Ref&lt;IEntry&gt;</c> accepts any entry. The domain core checks the target's type when the value is saved.
/// <para>
/// A reference the query engine read into the model's types carries what the read resolved: <see cref="Title"/>,
/// <see cref="Url"/> and, when the read included it, <see cref="Entry"/>. On a value being authored (a plan, a
/// migration, a test) and one read any other way they are empty. They never take part in equality, which is by
/// <see cref="Id"/>, and are never written back.
/// </para>
/// </summary>
public sealed class Ref<T> : IEquatable<Ref<T>>, IEntryReference where T : IEntry
{
    private readonly T? _entry;
    private readonly Func<NotIncludedException>? _notIncluded;

    public Ref(Guid id) => Id = id;

    internal Ref(Guid id, string? title, string? url, string? urlLocale, T? entry, Func<NotIncludedException>? notIncluded)
    {
        Id = id;
        Title = title;
        Url = url;
        UrlLocale = urlLocale;
        _entry = entry;
        _notIncluded = notIncluded;
    }

    /// <summary>The target entry's id. Empty for a required reference whose target the reader can't have (see <see cref="Entry"/>).</summary>
    public Guid Id { get; }

    /// <summary>The target's title, as read; null on a value being authored.</summary>
    public string? Title { get; }

    /// <summary>The target's URL in the locale read, as read; null for a target without a page and on a value being authored.</summary>
    public string? Url { get; }

    /// <summary>The locale <see cref="Url"/> is in: which host it is on, where each locale has its own.</summary>
    public string? UrlLocale { get; }

    /// <summary>
    /// The target itself, when the read included it. Null when it was included and isn't live, or is hidden from the
    /// reader (an optional reference to such a target is null itself, as in the Query API), and on a value being authored.
    /// Left out when the reference is serialized as JSON: an entry's whole JSON is its document.
    /// </summary>
    /// <exception cref="NotIncludedException">The read didn't include this reference; the message names the include to add.</exception>
    [JsonIgnore]
    public T? Entry => _notIncluded is null ? _entry : throw _notIncluded();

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
/// The Query API returns it as an asset stub. One the query engine read into the model's types carries its
/// <see cref="File"/>, which is null on a value being authored, never takes part in equality (which is by
/// <see cref="Id"/>) and is never written back.
/// </summary>
public sealed class Asset<T> : IEquatable<Asset<T>>, IAssetReference where T : IAsset
{
    public Asset(Guid id) => Id = id;

    internal Asset(Guid id, AssetFile? file)
    {
        Id = id;
        File = file;
    }

    /// <summary>The asset entry's id. Empty for a required asset the reader can't have.</summary>
    public Guid Id { get; }

    /// <summary>What rendering the asset's file needs, as read; null on a value being authored.</summary>
    public AssetFile? File { get; }

    public static implicit operator Asset<T>(Guid id) => new(id);

    public bool Equals(Asset<T>? other) => other is not null && other.Id == Id;

    public override bool Equals(object? obj) => obj is Asset<T> other && Equals(other);

    public override int GetHashCode() => Id.GetHashCode();

    public override string ToString() => Id.ToString();
}

/// <summary>
/// An asset's file as the query engine read it: what an <c>&lt;img&gt;</c> or a download link needs, the same values as the
/// Query API's asset stub.
/// </summary>
public sealed record AssetFile
{
    /// <summary>The file's URL; null while the asset has no file. An image's presets and transforms are query parameters on it.</summary>
    public string? Url { get; init; }

    /// <summary>The file's media type, such as <c>image/jpeg</c>.</summary>
    public string? MediaType { get; init; }

    /// <summary>The width in pixels, for an image or a video the host could read.</summary>
    public int? Width { get; init; }

    /// <summary>The height in pixels, for an image or a video the host could read.</summary>
    public int? Height { get; init; }

    /// <summary>The duration in seconds, for video and audio when the host could read it; null when unknown.</summary>
    public double? Duration { get; init; }

    /// <summary>When the file was uploaded, in UTC; null when unknown.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>The text alternative in the locale read.</summary>
    public string? Alt { get; init; }

    /// <summary>Whether the picture is only decoration: no text alternative, and front ends render <c>alt=""</c>.</summary>
    public bool Decorative { get; init; }

    /// <summary>Where the image's subject is, when an editor said.</summary>
    public FocalPoint? FocalPoint { get; init; }

    /// <summary>A small stand-in to show while the image loads, when the host makes them.</summary>
    public string? Placeholder { get; init; }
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
/// action and rich-text links all use it, so internal links survive moves and renames. One the query engine read into
/// the model's types carries where it goes (<see cref="Url"/>) and the linked entry's <see cref="Title"/>; both are null
/// on a value being authored, never take part in equality and are never written back.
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

    /// <summary>
    /// Where the link goes, as read: an internal link's target URL with its query and anchor (null when the target has
    /// none), or an external link's <see cref="Href"/>. Null on a value being authored.
    /// </summary>
    public string? Url { get; private init; }

    /// <summary>The linked entry's title, as read; null for an external link and on a value being authored.</summary>
    public string? Title { get; private init; }

    /// <summary>The locale an internal link's <see cref="Url"/> is in: which host it is on, where each locale has its own.</summary>
    public string? UrlLocale { get; private init; }

    /// <summary>The link with what a read resolved for it.</summary>
    internal Link AsRead(string? url, string? title, string? urlLocale) => this with { Url = url, Title = title, UrlLocale = urlLocale };

    /// <summary>A required link whose target the reader can't have: it goes nowhere.</summary>
    internal static Link Nowhere { get; } = new(LinkKind.External, null, null, null, null);

    /// <summary>Equality is by what the link says, never by what a read resolved for it.</summary>
    public bool Equals(Link? other) =>
        other is not null && other.Kind == Kind && other.EntryId == EntryId && other.Anchor == Anchor && other.Query == Query && other.Href == Href;

    public override int GetHashCode() => HashCode.Combine(Kind, EntryId, Anchor, Query, Href);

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

    /// <summary>An embedded component from its value, so a list of them takes `[new Hero { … }]` too.</summary>
    public static implicit operator Component<T>(T value) => new(value);

    private Component()
    {
    }

    /// <summary>A required component the reader can't have: it has no value.</summary>
    internal static Component<T> Missing { get; } = new();

    private Component(Type sharedType, Guid entryId, string? key, T? value)
    {
        SharedType = sharedType;
        SharedEntryId = entryId;
        Key = key;
        Value = value;
    }

    /// <summary>A reference to a shared entry of a standalone component type.</summary>
    public static Component<T> Shared<TShared>(Guid entryId, string? key = null) where TShared : T => new(typeof(TShared), entryId, key, default);

    /// <summary>Used by generated serializers.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static Component<T> FromShared(Type sharedType, Guid entryId, string? key) => new(sharedType, entryId, key, default);

    /// <summary>A shared component as read, with its entry's fields and the locale of its document.</summary>
    internal static Component<T> FromShared(Type sharedType, Guid entryId, string? key, T? value, string? locale) =>
        new(sharedType, entryId, key, value) { SharedLocale = locale };

    /// <summary>The component's key, or null for one that hasn't been saved yet.</summary>
    public string? Key { get; }

    /// <summary>
    /// The component: an embedded one's own fields, or a shared one's as read (its entry's fields). Null for a shared
    /// component being authored, and for a required one that isn't there as read (the shared entry isn't live or is
    /// hidden from the reader, or the model no longer has its type); a template renders nothing for it. A shared
    /// component's fields never take part in equality and are never written back.
    /// </summary>
    public T? Value { get; }

    /// <summary>The shared entry a shared component refers to.</summary>
    public Guid? SharedEntryId { get; }

    /// <summary>The component type of the shared entry.</summary>
    [JsonIgnore]
    public Type? SharedType { get; }

    /// <summary>
    /// The locale of a shared component's document as read (its <c>sys.locale</c>: the reading locale, or one from its
    /// reading chain); null for one being authored. Not part of equality, never written back.
    /// </summary>
    [JsonIgnore]
    public string? SharedLocale { get; private init; }

    public bool IsShared => SharedEntryId is not null;

    object? IComponentValue.Instance => Value;

    public bool Equals(Component<T>? other) =>
        other is not null && other.Key == Key && other.SharedEntryId == SharedEntryId && other.SharedType == SharedType &&
        (IsShared || EqualityComparer<T?>.Default.Equals(other.Value, Value));

    public override bool Equals(object? obj) => obj is Component<T> other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Key, SharedEntryId, IsShared ? default : Value);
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

/// <summary>An asset of any type (<see cref="Asset{T}"/>), for code that shows files without knowing the type argument.</summary>
public interface IAssetReference : IEntryReference
{
    /// <summary>What rendering the asset's file needs, as read; null on a value being authored.</summary>
    AssetFile? File { get; }
}

/// <summary>A component value of any union (<see cref="Component{T}"/>), for code that writes values without knowing the type argument.</summary>
public interface IComponentValue
{
    string? Key { get; }

    /// <summary>The embedded component, or a shared one's fields as read; null for a shared one being authored.</summary>
    object? Instance { get; }

    Guid? SharedEntryId { get; }

    Type? SharedType { get; }

    /// <summary>The locale of a shared component's document as read; null for an embedded one and one being authored.</summary>
    string? SharedLocale => null;
}
