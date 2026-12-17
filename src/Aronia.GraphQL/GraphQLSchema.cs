using HotChocolate;
using HotChocolate.Language;
using HotChocolate.Types.Mutable.Serialization;
using Aronia.GraphQL.Sdl;
using Aronia.Schema;

namespace Aronia.GraphQL;

/// <summary>
/// The read-only GraphQL schema of a content model (docs/spec/06-api.md#graphql, ADR 0017), written from its manifest
/// by <see cref="SdlWriter"/>, the writer the model's build uses for the committed <c>aronia.graphql</c> (so the host
/// serves exactly that schema), with the names that tie it back to the content model: an object type per content type,
/// the <c>Entry</c> interface every entry type implements, an interface per entry interface fields are declared with
/// (<c>Ref&lt;IPage&gt;</c>) and a union per component interface (<c>Components&lt;ISection&gt;</c>) or per component field
/// allowing several types, a connection per listable type with <c>where</c> and <c>sort</c> inputs holding only
/// <c>[Filterable]</c> and <c>[Sortable]</c> fields, and the root fields <c>resolve</c>, <c>entry</c>, <c>entries</c>,
/// <c>tree</c>, <c>search</c>, a listing per type, its counts where it has a field to count by, and a field per singleton type.
/// </summary>
public sealed class GraphQLSchema
{
    private readonly SdlSchema _names;
    private readonly Dictionary<string, string> _typeKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ITypeSystemDefinitionNode> _definitions = new(StringComparer.Ordinal);

    private GraphQLSchema(ContentSchema content)
    {
        Content = content;
        _names = SdlWriter.Write(content.Json);
        if (_names.Errors.Count > 0)
        {
            throw new InvalidManifestException("The content model's GraphQL schema can't be written: " + string.Join(" ", _names.Errors));
        }
        foreach (var (key, name) in _names.TypeNames)
        {
            _typeKeys[name] = key;
        }
        Sdl = _names.Sdl;
        Definition = SchemaParser.Parse(Sdl);
        Document = Utf8GraphQLParser.Parse(Sdl);
        foreach (var definition in Document.Definitions)
        {
            if (definition is INamedSyntaxNode named and ITypeSystemDefinitionNode node)
            {
                _definitions[named.Name.Value] = node;
            }
        }
        EntryTypes = [.. content.Types.Where(IsEntryType)];
    }

    /// <summary>The content model it was written from.</summary>
    public ContentSchema Content { get; }

    /// <summary>The schema as SDL: what the model build commits as <c>aronia.graphql</c>.</summary>
    public string Sdl { get; }

    /// <summary>The schema as Hot Chocolate's validator reads it (its mutable type system model, parsed from <see cref="Sdl"/>: no resolvers, no executor).</summary>
    internal ISchemaDefinition Definition { get; }

    /// <summary>The schema's syntax tree: what variables are coerced against and introspection is answered from.</summary>
    internal DocumentNode Document { get; }

    /// <summary>Every entry type (what <c>resolve</c> and <c>entry</c> may return).</summary>
    internal IReadOnlyList<ContentTypeSchema> EntryTypes { get; }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ContentSchema, GraphQLSchema> Cache = [];

    /// <summary>The schema of a content model, written once per model (the read schema changes only when a plan applies).</summary>
    public static GraphQLSchema From(ContentSchema content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return Cache.GetValue(content, c => new GraphQLSchema(c));
    }

    /// <summary>The GraphQL name of a content type.</summary>
    public string TypeName(string typeKey) => _names.TypeNames.TryGetValue(typeKey, out var name) ? name : SdlWriter.Pascal(typeKey);

    /// <summary>The content type a GraphQL object type stands for, or null.</summary>
    public ContentTypeSchema? TypeOf(string graphQLName) => _typeKeys.TryGetValue(graphQLName, out var key) ? Content.FindType(key) : null;

    /// <summary>The GraphQL name of a plain object type.</summary>
    internal string ObjectName(string name) => _names.ObjectNames.TryGetValue(name, out var graph) ? graph : name;

    /// <summary>The union (or component interface's union) a component field returns, or null when it returns one component type directly.</summary>
    internal string? UnionOf(string owner, FieldSchema field) =>
        field.Manifest.Interface is { } declared && _names.InterfaceNames.TryGetValue(declared, out var name) ? name
        : _names.Unions.TryGetValue(owner + "." + field.Key, out var union) ? union
        : null;

    /// <summary>The listing root field's content type, by field name.</summary>
    internal ContentTypeSchema? Listing(string field) => _names.Listings.TryGetValue(field, out var key) ? Content.FindType(key) : null;

    /// <summary>The counts root field's content type, by field name.</summary>
    internal ContentTypeSchema? Counts(string field) => _names.Counts.TryGetValue(field, out var key) ? Content.FindType(key) : null;

    /// <summary>The singleton root field's content type, by field name.</summary>
    internal ContentTypeSchema? Singleton(string field) => _names.Singletons.TryGetValue(field, out var key) ? Content.FindType(key) : null;

    /// <summary>
    /// Whether a fragment's type condition applies to an entry of <paramref name="type"/>: its own object type, the
    /// <c>Entry</c> interface, or an interface it implements.
    /// </summary>
    internal bool Applies(ContentTypeSchema type, string condition) =>
        condition == TypeName(type.Key) || condition == "Entry" || (_names.Implements.TryGetValue(type.Key, out var interfaces) && interfaces.Contains(condition));

    /// <summary>Every type a reference with these targets may point to (any entry type when it names none).</summary>
    internal IReadOnlyList<ContentTypeSchema> Targets(IReadOnlyList<string> targets) =>
        targets.Count == 0 ? EntryTypes : [.. targets.Select(Content.FindType).OfType<ContentTypeSchema>()];

    /// <summary>A named type's definition in the schema, or null.</summary>
    internal ITypeSystemDefinitionNode? Find(string name) => _definitions.GetValueOrDefault(name);

    /// <summary>The schema's named type definitions, in schema order.</summary>
    internal IEnumerable<ITypeSystemDefinitionNode> Definitions => _definitions.Values;

    internal static bool IsEntryType(ContentTypeSchema type) => type.CanBeEntry && !type.IsComponent;
}
