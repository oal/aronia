using System.Text.Json.Nodes;

namespace Aronia;

/// <summary>
/// The generated registry of one model assembly: its schema manifest, its content types with their serializers, and
/// its sites. Produced by the source generator; never built by hand.
/// </summary>
public sealed class ContentModel(
    string manifestJson,
    string manifestHash,
    IReadOnlyList<IContentTypeInfo> types,
    IReadOnlyList<SiteDefinition> sites,
    IReadOnlyList<IObjectTypeInfo>? objects = null,
    IReadOnlyList<string>? packageTypeKeys = null)
{
    /// <summary>The schema manifest (<c>aronia.schema.json</c>) exactly as the build writes it.</summary>
    public string ManifestJson { get; } = manifestJson;

    /// <summary>The manifest hash (<c>sha256:…</c>).</summary>
    public string ManifestHash { get; } = manifestHash;

    public IReadOnlyList<IContentTypeInfo> Types { get; } = types;

    public IReadOnlyList<SiteDefinition> Sites { get; } = sites;

    /// <summary>The serializers of the plain objects that come from packages, by CLR type.</summary>
    public IReadOnlyList<IObjectTypeInfo> PackageObjects { get; } = objects ?? [];

    /// <summary>The keys of the content types that come from packages, by manifest key.</summary>
    public IReadOnlyList<string> PackageTypeKeys { get; } = packageTypeKeys ?? [];

    /// <summary>Finds the generated type info for a content type's CLR type.</summary>
    public ContentTypeInfo<T>? Find<T>() where T : class
    {
        foreach (var type in Types)
        {
            if (type is ContentTypeInfo<T> typed)
            {
                return typed;
            }
        }
        return null;
    }
}

/// <summary>A content type's generated metadata and serializers, without its CLR type.</summary>
public interface IContentTypeInfo
{
    /// <summary>The type's persistent key (<c>article</c>).</summary>
    string Key { get; }

    /// <summary>The C# type.</summary>
    Type ClrType { get; }

    /// <summary>Writes an instance's field values as a <c>fields</c> object, keyed by field key.</summary>
    JsonObject ToFields(object value);

    /// <summary>Reads an instance from a <c>fields</c> object. Throws when a required field is missing.</summary>
    object FromFields(JsonObject fields);

    /// <summary>Whether the type has <c>[Computed]</c> properties.</summary>
    bool HasComputed { get; }

    /// <summary>The values of the type's <c>[Computed]</c> properties for an instance read from <paramref name="fields"/>.</summary>
    JsonObject Compute(JsonObject fields);
}

/// <summary>A content type's (or a component type's) generated metadata and serializers.</summary>
public sealed class ContentTypeInfo<T>(string key, Func<T, JsonObject> toFields, Func<JsonObject, T> fromFields, Func<T, JsonObject>? computed = null) : IContentTypeInfo
    where T : class
{
    public bool HasComputed => computed is not null;

    public JsonObject Compute(JsonObject fields) => computed is null ? [] : computed(fromFields(fields));

    public string Key { get; } = key;

    public Type ClrType => typeof(T);

    public JsonObject ToFields(T value) => toFields(value);

    public T FromFields(JsonObject fields) => fromFields(fields);

    JsonObject IContentTypeInfo.ToFields(object value) => toFields((T)value);

    object IContentTypeInfo.FromFields(JsonObject fields) => fromFields(fields)!;
}

/// <summary>A package plain object's generated serializer, without its CLR type.</summary>
public interface IObjectTypeInfo
{
    /// <summary>The C# type.</summary>
    Type ClrType { get; }

    /// <summary>Writes an instance's field values as a <c>fields</c> object, keyed by field key.</summary>
    JsonObject ToFields(object value);
}

/// <summary>A package plain object's generated serializer.</summary>
public sealed class ObjectTypeInfo<T>(Func<T, JsonObject> toFields) : IObjectTypeInfo
{
    public Type ClrType => typeof(T);

    public JsonObject ToFields(T value) => toFields(value);

    JsonObject IObjectTypeInfo.ToFields(object value) => toFields((T)value);
}

/// <summary>A site declared in code.</summary>
public sealed record SiteDefinition(string Id, IReadOnlyList<string> Locales, UrlStrategy UrlStrategy)
{
    /// <summary>A site with explicit fallback chains (each locale's chain lists the locales after it, in order).</summary>
    public SiteDefinition(string id, IReadOnlyList<string> locales, UrlStrategy urlStrategy, IReadOnlyDictionary<string, IReadOnlyList<string>>? fallbacks)
        : this(id, locales, urlStrategy) => _fallbacks = fallbacks;

    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>>? _fallbacks;

    public string DefaultLocale => Locales[0];

    /// <summary>How a page is routed in a locale where only a fallback locale is live.</summary>
    public FallbackRouting FallbackRouting { get; init; }

    /// <summary>Whether reads show a fallback locale's value for an empty optional localized field (applied with M4).</summary>
    public bool FieldFallback { get; init; }

    /// <summary>
    /// Whether a path says its locale: true unless each locale is on its own host (<see cref="UrlStrategy.HostPerLocale"/>
    /// with more than one locale), where every locale's paths start at <c>/</c> and a read by path names the locale.
    /// </summary>
    public bool PathsNameLocale => UrlStrategy != UrlStrategy.HostPerLocale || Locales.Count == 1;

    /// <summary>
    /// The locales a path may be in: the one its prefix names (<see cref="LocaleOfPath"/>), or every locale when paths
    /// don't name one (<see cref="PathsNameLocale"/>), default first.
    /// </summary>
    public IReadOnlyList<string> LocalesOfPath(string path) => PathsNameLocale ? [LocaleOfPath(path)] : Locales;

    /// <summary>
    /// The locale a path belongs to: the locale whose prefix it starts with, or the default locale when only the default
    /// locale goes without one. With a host per locale a path names no locale, and this is the default locale: callers
    /// that read by path take the locale from the host or the request instead (<see cref="PathsNameLocale"/>).
    /// </summary>
    public string LocaleOfPath(string path)
    {
        foreach (var locale in Locales)
        {
            var prefix = PathPrefix(locale);
            if (prefix.Length > 0 && (path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal)))
            {
                return locale;
            }
        }
        return DefaultLocale;
    }

    /// <summary>
    /// The locales after <paramref name="locale"/> in its fallback chain: as declared with <c>[Fallback]</c>, otherwise
    /// the site's default locale (nothing for the default locale itself).
    /// </summary>
    public IReadOnlyList<string> Fallbacks(string locale) =>
        _fallbacks is not null && _fallbacks.TryGetValue(locale, out var chain) ? chain
        : locale == DefaultLocale || !Locales.Contains(locale) ? [] : [DefaultLocale];

    /// <summary>The locale itself followed by its fallback chain: the order in which entries are looked for.</summary>
    public IReadOnlyList<string> FallbackChain(string locale) => [locale, .. Fallbacks(locale)];

    /// <summary>
    /// The path prefix for a locale: <c>/en</c> with a locale prefix (none for the default locale with
    /// <see cref="UrlStrategy.LocalePrefixExceptDefault"/>), empty for a single-locale site and with a host per locale.
    /// </summary>
    public string PathPrefix(string locale) => UrlStrategy switch
    {
        UrlStrategy.LocalePrefix => "/" + locale,
        UrlStrategy.LocalePrefixExceptDefault when locale != DefaultLocale => "/" + locale,
        _ => "",
    };

    public bool Equals(SiteDefinition? other) =>
        other is not null && other.Id == Id && other.UrlStrategy == UrlStrategy && other.Locales.SequenceEqual(Locales) &&
        other.FallbackRouting == FallbackRouting && other.FieldFallback == FieldFallback &&
        Locales.All(l => other.Fallbacks(l).SequenceEqual(Fallbacks(l)));

    public override int GetHashCode() => HashCode.Combine(Id, UrlStrategy, Locales.Count);
}
