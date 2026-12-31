using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aronia.Content;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Serialization;

namespace Aronia.Reading;

/// <summary>
/// Between the model's C# types and the engine: includes as <see cref="Selection"/>s, and shaped documents as instances
/// made by the generated readers. The code's schema names fields by property; the engine reads with
/// <see cref="SchemaView.ReadSchema"/>, which differs while a schema plan is pending, so keys are translated on the
/// way in and documents upgraded on the way out. It is of one <paramref name="view"/>, as the reads that use it are.
/// </summary>
internal sealed partial class ReadModel(SchemaView view, ContentModel model, ILogger logger)
{
    public SchemaView View => view;

    private static readonly IReadOnlyDictionary<string, FieldSelection> NoFields = new Dictionary<string, FieldSelection>(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, Selection> NoFragments = new Dictionary<string, Selection>(StringComparer.Ordinal);

    private readonly Dictionary<string, IContentTypeInfo> _byKey = model.Types.ToDictionary(t => t.Key, StringComparer.Ordinal);

    private ContentSchema Code => view.Schema;

    // ---------------------------------------------------------------------------------------------------------------
    // Types and fields
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A field's key as a C# name, for messages and paths, such that <see cref="FieldKey"/> gives the key again: the
    /// property's own name but for an acronym's case (<c>SeoAuthor</c> for <c>SEOAuthor</c>), or the key itself where a
    /// capital would make another key (<c>iOSAuthor</c>).
    /// </summary>
    internal static string PropertyName(string key)
    {
        var name = char.ToUpperInvariant(key[0]) + key[1..];
        return FieldKey(name) == key ? name : key;
    }

    /// <summary>A field's key: its property's name in camelCase, the manifest's rule (a key comes back as it is).</summary>
    internal static string FieldKey(string property) => JsonNamingPolicy.CamelCase.ConvertName(property);

    /// <summary>The entry types <paramref name="clr"/> stands for: itself, or every one that implements or derives from it.</summary>
    public IReadOnlyList<ContentTypeSchema> EntryTypes(Type clr, SiteDefinition site)
    {
        var types = _byKey.Values.Where(t => clr.IsAssignableFrom(t.ClrType)).Select(t => Code.FindType(t.Key)).OfType<ContentTypeSchema>().Where(t => t.CanBeEntry).ToList();
        if (types.Count == 0)
        {
            throw new InvalidOperationException($"{clr.Name} isn't an entry type of the model, nor an interface one has.");
        }
        var here = types.Where(t => t.AllowedSites is null || t.AllowedSites.Contains(site.Id)).ToList();
        return here.Count > 0 ? here : throw new InvalidOperationException($"{clr.Name} isn't allowed in the site '{site.Id}'.");
    }

    /// <summary>The key the engine reads a type by, or null when the applied schema doesn't have it yet.</summary>
    public string? ReadKey(ContentTypeSchema type) => ReadType(type)?.Key;

    /// <summary>The key the engine reads a type's field by, or null when the applied schema doesn't have it yet.</summary>
    public string? ReadKey(ContentTypeSchema type, FieldSchema field) => ReadType(type) is { } read ? ReadField(read, type, field)?.Key : null;

    /// <summary>The C# type of a code schema type.</summary>
    private Type ClrTypeOf(IFieldSet set) =>
        set is ContentTypeSchema type && _byKey.TryGetValue(type.Key, out var info) ? info.ClrType : typeof(object);

    private ContentTypeSchema? ReadType(ContentTypeSchema type) =>
        view.IsPending ? view.ReadSchema.FindType(type.Key) ?? type.RenamedFrom.Select(view.ReadSchema.FindType).FirstOrDefault(t => t is not null) : type;

    private static FieldSchema? ReadField(IFieldSet read, IFieldSet code, FieldSchema field) =>
        read.FindField(field.Key)
        ?? field.EarlierKeys.Select(read.FindField).FirstOrDefault(f => f is not null)
        ?? field.NewerKeys.Select(read.FindField).FirstOrDefault(f => f is not null)
        // A new field may have the earlier key of one the model has too: what is stored is that one's.
        ?? read.Fields.FirstOrDefault(f => (f.EarlierKeys.Contains(field.Key) || f.NewerKeys.Contains(field.Key)) && code.FindField(f.Key) is null);

    // ---------------------------------------------------------------------------------------------------------------
    // Includes as selections
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>What a front end's declared includes come to under one applied schema.</summary>
    private sealed record Compiled(ContentSchema Schema)
    {
        /// <summary>Selections by what they depend on: the site (it decides which types there are), the type read, whether a template renders it, and the read's own includes.</summary>
        public ConcurrentDictionary<(string Site, Type Clr, bool Template, string Own), Selection> Entries { get; } = new();

        /// <summary>The includes inside a component type, by how deep it sits: the same object wherever the type is allowed.</summary>
        public ConcurrentDictionary<(string Component, int Nesting), Selection?> Components { get; } = new();
    }

    /// <summary>How many selections are kept per set of includes. Reads name their includes in code, so there are few; this bounds one that makes them up.</summary>
    private const int MaxCompiled = 1000;

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ReadIncludes, Compiled> _compiled = new();

    /// <summary>
    /// What a read of entries of type <paramref name="clr"/> selects: every field, with the declared includes of its
    /// components, of the entry itself when <paramref name="template"/> (a template renders it), and the read's own.
    /// Worked out, and checked by the engine, once per schema: requests share it.
    /// </summary>
    public Selection Select(SiteDefinition site, Type clr, IReadOnlyList<ContentTypeSchema> types, ReadIncludes includes, bool template, IReadOnlyList<IReadOnlyList<string>> own)
    {
        var read = view.ReadSchema;
        if (!_compiled.TryGetValue(includes, out var compiled) || compiled.Schema != read)
        {
            compiled = new Compiled(read);
            _compiled.AddOrUpdate(includes, compiled);
        }
        var key = (site.Id, clr, template, string.Join('|', own.Select(p => string.Join('.', p))));
        if (compiled.Entries.TryGetValue(key, out var selection))
        {
            return selection;
        }
        selection = Build(types, includes, template, own, compiled).Reusable();
        return compiled.Entries.Count < MaxCompiled ? compiled.Entries.GetOrAdd(key, selection) : selection;
    }

    private Selection Build(IReadOnlyList<ContentTypeSchema> types, ReadIncludes includes, bool template, IReadOnlyList<IReadOnlyList<string>> own, Compiled compiled)
    {
        foreach (var path in own)
        {
            // A path one of the types has is fine; one no type has is a mistake, named for the first.
            if (types.All(t => !Starts(t, path)))
            {
                throw Bad(types[0].Manifest.Name, path, $"{types[0].Manifest.Name} has no property '{(path.Count > 0 ? path[0] : "")}'");
            }
        }
        var fragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            if (ReadType(type) is not { } read)
            {
                continue;
            }
            var selection = InsideComponents(type, read, includes, 0, compiled);
            foreach (var path in (template ? includes.For(_byKey[type.Key].ClrType) : []).Concat(own.Where(p => Starts(type, p))))
            {
                selection = Merge(selection, Follow(type, read, path, 0, 0, type.Manifest.Name));
            }
            if (selection is not null)
            {
                fragments[read.Key] = selection;
            }
        }
        // Per type, as `...article{…}`: an entry by id may turn out to be of another type than the one asked for.
        return fragments.Count == 0 ? Selection.All : new Selection(true, false, NoFields, fragments);
    }

    private static bool Starts(IFieldSet set, IReadOnlyList<string> path) => path.Count > 0 && set.FindField(FieldKey(path[0])) is { BuiltIn: false };

    private static Selection? Merge(Selection? a, Selection? b) => a is null ? b : b is null ? a : Selection.Merge(a, b);

    /// <summary>One field with a selection inside it, and every other field as it is.</summary>
    private static Selection With(string key, Selection inner) =>
        new(true, false, new Dictionary<string, FieldSelection>(StringComparer.Ordinal) { [key] = new(inner, inner, []) }, NoFragments);

    /// <summary>The includes component views declare, for every component the type can hold (null when there are none).</summary>
    private Selection? InsideComponents(IFieldSet code, IFieldSet read, ReadIncludes includes, int nesting, Compiled compiled)
    {
        if (includes.Declared.Count == 0)
        {
            return null;
        }
        Selection? result = null;
        foreach (var field in code.Fields)
        {
            if (ReadField(read, code, field) is not { } readField)
            {
                continue;
            }
            switch (field.Kind)
            {
                case FieldKind.Object or FieldKind.Objects when field.Object is { } inner && readField.Object is { } readInner:
                    if (InsideComponents(inner, readInner, includes, nesting, compiled) is { } inside)
                    {
                        result = Merge(result, With(readField.Key, inside));
                    }
                    break;
                case FieldKind.Component or FieldKind.Components or FieldKind.RichText when field.Components.Count > 0 && nesting < ValueNormalizer.MaxComponentDepth:
                {
                    var fragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
                    foreach (var (component, readComponent) in Allowed(field, readField))
                    {
                        var selection = compiled.Components.GetOrAdd((component.Key, nesting + 1), _ =>
                        {
                            var inside = InsideComponents(component, readComponent, includes, nesting + 1, compiled);
                            foreach (var path in includes.For(_byKey[component.Key].ClrType))
                            {
                                inside = Merge(inside, Follow(component, readComponent, path, 0, 0, component.Manifest.Name));
                            }
                            return inside;
                        });
                        if (selection is not null)
                        {
                            fragments[readComponent.Key] = selection;
                        }
                    }
                    if (fragments.Count > 0)
                    {
                        result = Merge(result, With(readField.Key, new Selection(true, false, NoFields, fragments)));
                    }
                    break;
                }
            }
        }
        return result;
    }

    private IEnumerable<(ContentTypeSchema Code, ContentTypeSchema Read)> Allowed(FieldSchema field, FieldSchema read) =>
        from key in field.Components
        let component = Code.FindType(key)
        where component is not null
        let readComponent = ReadType(component)
        where readComponent is not null && read.Components.Contains(readComponent.Key)
        select (component, readComponent);

    /// <summary>The selection of one include path from <paramref name="at"/> on; null where the applied schema doesn't have the field yet.</summary>
    private Selection? Follow(IFieldSet code, IFieldSet read, IReadOnlyList<string> path, int at, int references, string owner)
    {
        if (at >= path.Count)
        {
            throw Bad(owner, path, "it names no reference");
        }
        var name = path[at];
        var last = at == path.Count - 1;
        if (code.FindField(FieldKey(name)) is not { BuiltIn: false } field)
        {
            throw Bad(owner, path, $"{NameOf(code)} has no property '{name}'");
        }
        var readField = ReadField(read, code, field);
        switch (field.Kind)
        {
            case FieldKind.Ref or FieldKind.Refs:
            {
                if (references == SelectParser.MaxDepth)
                {
                    throw Bad(owner, path, $"it goes more than {SelectParser.MaxDepth} references deep; read the entry with a query of its own");
                }
                if (last)
                {
                    if (readField is null)
                    {
                        return null;
                    }
                    // A reference with no target type in the model (an optional package reference) has nothing to expand:
                    // include it as a stub, so asking to include it never asks for a target that can't exist.
                    if (field.Targets.Count == 0)
                    {
                        return new Selection(true, false,
                            new Dictionary<string, FieldSelection>(StringComparer.Ordinal) { [readField.Key] = new FieldSelection(null, null, []) },
                            NoFragments);
                    }
                    return With(readField.Key, Selection.All);
                }
                if (field.Targets.Count == 0)
                {
                    var selected = string.Join(".", path.Take(at + 1).Select(FieldKey));
                    throw Bad(owner, path, $"'{selected}' has no target types, so nothing in it can be selected");
                }
                var targets = field.Targets.Select(Code.FindType).OfType<ContentTypeSchema>().ToList();
                var having = targets.Where(t => t.FindField(FieldKey(path[at + 1])) is { BuiltIn: false }).ToList();
                if (having.Count == 0)
                {
                    throw Bad(owner, path, $"{string.Join(" and ", targets.Select(t => t.Manifest.Name))} {(targets.Count == 1 ? "has" : "have")} no property '{path[at + 1]}'");
                }
                var fragments = Each(having, t => Follow(t, ReadType(t) ?? t, path, at + 1, references + 1, owner));
                return readField is null ? null
                    : With(readField.Key, targets.Count == 1 ? fragments.Values.FirstOrDefault() ?? Selection.All : new Selection(true, false, NoFields, fragments));
            }
            case FieldKind.Object or FieldKind.Objects when field.Object is { } inner:
                if (last)
                {
                    throw Bad(owner, path, $"{name} is a plain object, which is always read whole; name a reference in it");
                }
                return Follow(inner, readField?.Object ?? (IFieldSet)inner, path, at + 1, references, owner) is { } inside && readField is not null ? With(readField.Key, inside) : null;
            case FieldKind.Component or FieldKind.Components:
            case FieldKind.RichText when field.Components.Count > 0:
            {
                if (last)
                {
                    throw Bad(owner, path, $"{name} holds components, which are always read whole; name a reference in them, or put the include on the component's view");
                }
                var having = field.Components.Select(Code.FindType).OfType<ContentTypeSchema>().Where(t => t.FindField(FieldKey(path[at + 1])) is { BuiltIn: false }).ToList();
                if (having.Count == 0)
                {
                    throw Bad(owner, path, $"no component {name} allows has a property '{path[at + 1]}'");
                }
                var fragments = Each(having, t => Follow(t, ReadType(t) ?? t, path, at + 1, references, owner));
                return readField is null || fragments.Count == 0 ? null : With(readField.Key, new Selection(true, false, NoFields, fragments));
            }
            case FieldKind.Asset:
                throw Bad(owner, path, $"{name} is an asset, which carries its file without an include");
            case FieldKind.Link:
                throw Bad(owner, path, $"{name} is a link, which carries its URL and title without an include");
            default:
                throw Bad(owner, path, $"{name} isn't a reference");
        }
    }

    private Dictionary<string, Selection> Each(IEnumerable<ContentTypeSchema> types, Func<ContentTypeSchema, Selection?> follow)
    {
        var fragments = new Dictionary<string, Selection>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            if (follow(type) is { } selection && ReadType(type) is { } read)
            {
                fragments[read.Key] = selection;
            }
        }
        return fragments;
    }

    private static string NameOf(IFieldSet set) => set switch
    {
        ContentTypeSchema type => type.Manifest.Name,
        ObjectSchema obj => obj.Name,
        _ => "it",
    };

    private static ArgumentException Bad(string owner, IReadOnlyList<string> path, string why) =>
        new($"The include {Quoted(path)} of {owner} can't be read: {why}.");

    internal static string Quoted(IReadOnlyList<string> path) => "(" + string.Join(", ", path.Select(p => $"\"{p}\"")) + ")";

    /// <summary>Checks every declared include against the model: what a mistake in one throws when it is read, at startup.</summary>
    public void Check(ReadIncludes includes)
    {
        foreach (var declared in includes.Declared)
        {
            var types = _byKey.Values.Where(t => declared.Model.IsAssignableFrom(t.ClrType)).Select(t => Code.FindType(t.Key)).OfType<ContentTypeSchema>().ToList();
            if (types.Count == 0)
            {
                throw Bad(declared.Model.Name, declared.Path, $"{declared.Model.Name} isn't a content type of the model");
            }
            foreach (var type in types)
            {
                Follow(type, ReadType(type) ?? type, declared.Path, 0, 0, type.Manifest.Name);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Documents as instances
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// An entry as the engine shaped it, as an instance of its C# type, with what the read resolved on its references; null
    /// when the code's model no longer has its type (a schema plan that removes it is pending).
    /// </summary>
    /// <param name="document">The entry as the engine shaped it.</param>
    /// <param name="selection">What the read selected.</param>
    /// <param name="query">The read is a list's (a query): a missing include goes in the query.</param>
    /// <param name="template">The read is a page a template renders (its includes apply): a missing include goes there.</param>
    /// <param name="includes">The read's declared includes, which know the classes that render model types.</param>
    /// <param name="reader">Who the read is for: the instances' computed properties give nothing where they don't admit it.</param>
    /// <param name="projected">The read is a typed projection's, whose computed properties are the stored values.</param>
    public object? ReadEntry(JsonObject document, Selection selection, bool query, bool template, ReadIncludes includes, Reader reader, bool projected = false)
    {
        var key = (string)document["type"]!;
        if (Code.FindTypeOrAlias(key) is not { } type)
        {
            Skipped("entry type", key, "entries");
            return null;
        }
        return Read(type, document["fields"] as JsonObject ?? [], new Level(this, type, selection.ForEntryType(key), type.Manifest.Name, [],
            query ? Declaration.Query : template ? Declaration.Template : Declaration.Read)
        {
            Declared = includes,
            OwnerType = _byKey[type.Key].ClrType,
            Reader = reader,
            Projected = projected,
        });
    }

    /// <summary>A reference's stub as a reference with the target's title and URL; a count has nothing to include the target with.</summary>
    public Ref<T> ReadStub<T>(string field, JsonObject stub) where T : IEntry =>
        FieldJson.Read(StubLevel.Instance, new JsonObject { [field] = stub.DeepClone() }, f => FieldJson.ToRef<T>(f, field)!);

    private sealed class StubLevel : ReadLevel
    {
        public static StubLevel Instance { get; } = new();

        public override ReadLevel Inside(string field, string? component) => this;

        public override bool Includes(string field) => false;

        public override object? ReadEntry(string field, string type, JsonObject fields) => null;

        public override NotIncludedException NotIncluded(string field) =>
            new($"Counting by {PropertyName(field)} reads its targets' Title and Url, not their Entry: read the entries by id (EntriesAsync) for their fields.", [PropertyName(field)]);
    }

    private readonly ConcurrentDictionary<(string What, string Name, string Where), bool> _skipped = new();

    /// <summary>Content names something the model no longer has: the read goes on without it, and the log says so once.</summary>
    private void Skipped(string what, string name, string where)
    {
        if (_skipped.Count < MaxCompiled && _skipped.TryAdd((what, name, where), true))
        {
            LogSkipped(what, name, where);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Content holds the {What} '{Name}' in {Where}, which this host's model doesn't have: reads as C# types leave it out. Migrate the content (aronia schema plan), or bring the {What} back.")]
    private partial void LogSkipped(string what, string name, string where);

    private object Read(ContentTypeSchema type, JsonObject fields, ReadLevel level)
    {
        // While a schema plan is pending the engine serves the applied schema's shape; the generated readers read the code's.
        var current = view.IsPending ? type.Upgrade(fields) : fields;
        if (view.IsPending)
        {
            ComputedValues.Keep(type, fields, current);
        }
        var info = _byKey[type.Key];
        var instance = FieldJson.Read(level, current, info.FromFields);
        if (level is Level at)
        {
            Restrict(instance, type, at.Reader);
            if (at.Projected)
            {
                AttachComputedValues(instance, type, ReadType(type), info.ClrType, fields, current, at.Reader);
            }
        }
        return instance;
    }

    /// <summary>
    /// Tells an instance which of its computed values the reader doesn't get: its getters run on the fields it was read with, which may be
    /// everyone's (docs/spec/04-schema.md#computed-values-rules). The code's rule and the applied schema's both hold.
    /// </summary>
    private void Restrict(object instance, ContentTypeSchema type, Reader reader)
    {
        if (instance is not IComputedAccess access)
        {
            return;
        }
        var read = ReadType(type);
        List<string>? hidden = null;
        foreach (var field in type.Computed)
        {
            if (!field.Admits(reader) || read?.Computed.FirstOrDefault(c => c.Key == field.Key)?.Admits(reader) == false)
            {
                (hidden ??= []).Add(field.Key);
            }
        }
        if (hidden is not null)
        {
            access.Restrict(new ComputedAccess(hidden));
        }
    }

    /// <summary>Where an include that is missing would be declared.</summary>
    private enum Declaration
    {
        /// <summary>The template that renders the page (a resolved path).</summary>
        Template,

        /// <summary>The read itself (an entry by id, a singleton): its <c>include</c>.</summary>
        Read,
        Query,
        ComponentView,
    }

    /// <summary>A level of a typed read: the fields it has, what the read selected of them, and how an include would name them.</summary>
    private sealed class Level(ReadModel model, IFieldSet? set, Selection? selection, string owner, IReadOnlyList<string> path, Declaration declared) : ReadLevel
    {
        /// <summary>Whether this level is in an included entry: an include there is a longer path, never a component view's.</summary>
        private bool Included { get; init; }

        /// <summary>The read's declared includes, which know the classes that render model types.</summary>
        public ReadIncludes Declared { get; init; } = ReadIncludes.None;

        /// <summary>The C# type of the owner (the entry read, or the component a view renders), for naming its renderer.</summary>
        public Type? OwnerType { get; init; }

        /// <summary>Who the read is for.</summary>
        public required Reader Reader { get; init; }

        /// <summary>Whether it is a typed projection, which reads the stored computed values of each level it builds.</summary>
        public bool Projected { get; init; }

        private FieldSelection? Of(string key) =>
            selection is null ? null
            : selection.Fields.GetValueOrDefault(key)
                ?? set?.FindField(key)?.EarlierKeys.Select(selection.Fields.GetValueOrDefault).FirstOrDefault(f => f is not null);

        public override bool Includes(string field) => Of(field)?.Expand is not null;

        public override ReadLevel Inside(string field, string? component)
        {
            var inner = Of(field)?.Nested;
            IReadOnlyList<string> at = [.. path, PropertyName(field)];
            if (component is null)
            {
                return new Level(model, set?.FindField(field)?.Object, inner, owner, at, declared)
                {
                    Included = Included, Declared = Declared, OwnerType = OwnerType, Reader = Reader, Projected = Projected,
                };
            }
            var type = model.Code.FindTypeOrAlias(component);
            var own = inner is null ? null
                : inner.Fragments.ContainsKey(component) ? inner.ForComponent(component)
                : type?.RenamedFrom.FirstOrDefault(inner.Fragments.ContainsKey) is { } earlier ? inner.ForComponent(earlier)
                : inner.ForComponent(component);
            return Included
                ? new Level(model, type, own, owner, at, declared) { Included = true, Declared = Declared, OwnerType = OwnerType, Reader = Reader, Projected = Projected }
                : new Level(model, type, own, type?.Manifest.Name ?? component, [], Declaration.ComponentView)
                {
                    Declared = Declared,
                    OwnerType = type is not null && model._byKey.TryGetValue(type.Key, out var info) ? info.ClrType : null,
                    Reader = Reader, Projected = Projected,
                };
        }

        private string Where(string field) => $"{(set is null ? owner : NameOf(set))}.{field}";

        public override bool AllowsComponent(string field, string type, bool shared)
        {
            var allowed = set?.FindField(field) is not { } at || (at.Components.Contains(type) && (!shared || model.Code.FindType(type) is { Standalone: true }));
            if (!allowed)
            {
                model.Skipped(shared ? "shared component type" : "component type", type, Where(field));
            }
            return allowed;
        }

        public override bool HasMember(string field, string member)
        {
            var has = set?.FindField(field) is not { EnumValues.Count: > 0 } at || at.EnumValues.Contains(member);
            if (!has)
            {
                model.Skipped("enum member", member, Where(field));
            }
            return has;
        }

        public override object? ReadComponent(string field, string type, JsonObject fields) =>
            AllowsComponent(field, type, shared: false) && model.Code.FindType(type) is { } component ? model.Read(component, fields, Inside(field, type)) : null;

        public override JsonObject Authored(string field, JsonObject document)
        {
            var value = (JsonObject)document.DeepClone();
            if (set is not null)
            {
                ReferenceExpander.Collapse(model.Code, set, new JsonObject { [field] = value });
            }
            return value;
        }

        public override object? ReadEntry(string field, string type, JsonObject fields) =>
            model.Code.FindTypeOrAlias(type) is { } target
                ? model.Read(target, fields, new Level(model, target, Of(field)?.Expand?.ForEntryType(type), owner, [.. path, PropertyName(field)], declared)
                {
                    Included = true, Declared = Declared, OwnerType = OwnerType, Reader = Reader, Projected = Projected,
                })
                : null;

        public override NotIncludedException NotIncluded(string field)
        {
            IReadOnlyList<string> include = [.. path, PropertyName(field)];
            var add = declared switch
            {
                Declaration.Query => $"add .Include{Quoted(include)} to the query",
                Declaration.ComponentView => $"add [Include{Quoted(include)}] to the component view of {owner}{Named()}",
                Declaration.Read => $"name it in the read (include: [\"{string.Join(".", include)}\"])",
                _ => $"add [Include{Quoted(include)}] to the template of {owner}{Named()}",
            };
            // Worked out only when the message is made: most reads never make one.
            string Named() => OwnerType is not null && Declared.RendererOf(OwnerType) is { } renderer ? $" ({renderer})" : "";
            return new NotIncludedException(
                $"{owner}.{string.Join(".", include)} wasn't included in this read, so its Entry isn't here: {add}. Its Title and Url are there without it.", include);
        }
    }
}
