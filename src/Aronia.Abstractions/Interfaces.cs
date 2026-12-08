namespace Aronia;

/// <summary>An entry: a piece of content with one stable identity. Content types declared with <see cref="EntryAttribute"/> implement it.</summary>
public interface IEntry;

/// <summary>The non-generic base of every page type, for references that accept any page.</summary>
public interface IPage : IEntry;

/// <summary>
/// A routable content type. A page type may declare <c>public static RoutePattern&lt;T&gt; Route { get; }</c>;
/// without one it is a tree page (<c>RoutePattern.For&lt;T&gt;().Parent().Slug()</c>).
/// </summary>
public interface IPage<TSelf> : IPage where TSelf : IPage<TSelf>;

/// <summary>
/// A component type: a structured fragment embedded in an entry's fields. Declare it with
/// <see cref="ComponentAttribute"/>. An interface that extends it defines a union of component types
/// (<c>public interface ISection : IComponent;</c>).
/// </summary>
public interface IComponent;

/// <summary>An asset: an entry whose content is a file plus its metadata.</summary>
public interface IAsset : IEntry;

/// <summary>An image asset type.</summary>
public interface IImage : IAsset;

/// <summary>A video asset type.</summary>
public interface IVideo : IAsset;

/// <summary>An audio asset type.</summary>
public interface IAudio : IAsset;

/// <summary>A file (document) asset type.</summary>
public interface IFile : IAsset;

/// <summary>
/// A content model: the generated registry of the content types and sites in one assembly. Declare one per model
/// assembly as <c>public sealed partial class SiteModel : IContentModel;</c> and the source generator implements it.
/// </summary>
public interface IContentModel
{
    static abstract ContentModel Model { get; }
}

/// <summary>
/// A site declared in code. Declare it as <c>[Site("main", "en")] public sealed partial class MainSite : ISite;</c>
/// and the source generator implements it.
/// </summary>
public interface ISite
{
    static abstract SiteDefinition Definition { get; }
}

/// <summary>
/// A taxonomy term type (tags, categories): an entry type that implements it gets an optional built-in <c>parent</c>
/// reference to another term of its type, so taxonomies can be hierarchical.
/// </summary>
public interface ITerm<TSelf> : IEntry where TSelf : ITerm<TSelf>;

/// <summary>A permission, declared as a type so it is referenced by symbol (<c>public sealed class SeoPermission : IPermission;</c>).</summary>
public interface IPermission;
