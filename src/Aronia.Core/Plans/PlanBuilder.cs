using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Serialization;

namespace Aronia.Plans;

/// <summary>An entry a plan creates or names: its id (deterministic for a keyed step) and its key. Converts to a reference.</summary>
public readonly record struct PlanRef<T>(Guid Id, string? Key) where T : class, IEntry
{
    public static implicit operator Ref<T>(PlanRef<T> entry) => new(entry.Id);

    public static implicit operator Guid(PlanRef<T> entry) => entry.Id;
}

/// <summary>
/// The typed C# builder for plans (docs/spec/08-agents.md#typed-plans-in-c): module tools, content migrations, seed code
/// and tests describe content changes with it, without naming a type or field with a string. Values go through the
/// model's generated serializers. It produces a <see cref="PlanDocument"/>, applied with <c>plans.apply</c>.
/// </summary>
public sealed class PlanBuilder
{
    private readonly ContentModel _model;
    private readonly List<PlanStep> _steps = [];
    private Schema.ContentSchema? _schema;
    private bool _publish;

    /// <summary>A plan. With a <paramref name="ns"/>, keyed steps get the same ids every time (an idempotent seed); without, one is derived from the title.</summary>
    public PlanBuilder(ContentModel model, string title, Guid? ns = null)
    {
        _model = model;
        Title = title;
        Namespace = ns ?? DeterministicId.Create(PlanNamespaces.Titles, title);
    }

    public string Title { get; }

    public Guid Namespace { get; }

    /// <summary>The id a key gets in this plan.</summary>
    public Guid IdOf(string key) => DeterministicId.Create(Namespace, key);

    /// <summary>
    /// Creates an entry in a site, named by its class's generated definition (<c>site: MainSite.Definition</c>), or
    /// updates the one an earlier application created (upsert by the deterministic id of <paramref name="key"/>).
    /// Pages take a <paramref name="slug"/> and, in the tree, a <paramref name="parent"/>.
    /// </summary>
    public PlanRef<T> Create<T>(string key, T value, SiteDefinition site, Guid? parent = null, string? slug = null, string? locale = null) where T : class, IEntry
    {
        ArgumentNullException.ThrowIfNull(site);
        return Create(key, value, site.Id, parent, slug, locale);
    }

    /// <summary>
    /// Creates an entry, or updates the one an earlier application created (upsert by the deterministic id of
    /// <paramref name="key"/>). Pages take a <paramref name="slug"/> and, in the tree, a <paramref name="parent"/>.
    /// A site-scoped entry names its <paramref name="site"/> by id here: use this form for an id known only at runtime,
    /// and the <see cref="SiteDefinition"/> overload when the code names one site.
    /// </summary>
    public PlanRef<T> Create<T>(string key, T value, string? site = null, Guid? parent = null, string? slug = null, string? locale = null) where T : class, IEntry
    {
        var info = Info<T>();
        var fields = Fields(info, value, key);
        if (slug is not null)
        {
            fields["slug"] = slug;
        }
        _steps.Add(new PlanStep
        {
            Create = info.Key,
            Key = key,
            Site = site,
            Parent = parent is { } p ? JsonValue.Create(p.ToString()) : null,
            Locale = locale,
            Fields = fields,
        });
        return new PlanRef<T>(IdOf(key), key);
    }

    /// <summary>Changes fields of an entry (one this plan creates, or any by id) with typed setters.</summary>
    public PlanBuilder Update<T>(Guid entry, Action<EntryPlan<T>> edit, string? locale = null) where T : class, IEntry
    {
        var plan = new EntryPlan<T>(_model);
        edit(plan);
        if (plan.Changes.Count == 0)
        {
            return this;
        }
        // An entry this plan creates (in the same locale) takes the changes into its create step, so the step stays the
        // whole state the plan wants and applying the plan again finds nothing to change.
        var created = _steps.FindIndex(s => s.Create is not null && s.Key is { } key && IdOf(key) == entry && s.Locale == locale);
        if (created >= 0 && _steps[created].Fields is { } fields)
        {
            foreach (var (key, value) in plan.Changes)
            {
                fields[key] = value?.DeepClone();
            }
            return this;
        }
        _steps.Add(new PlanStep { Set = JsonValue.Create(entry.ToString()), Locale = locale, Fields = plan.Changes });
        return this;
    }

    /// <summary>Moves a tree page under another (or to the root).</summary>
    public PlanBuilder Move(Guid page, Guid? parent)
    {
        _steps.Add(new PlanStep { Move = JsonValue.Create(page.ToString()), Parent = parent is { } p ? JsonValue.Create(p.ToString()) : null });
        return this;
    }

    public PlanBuilder Delete(Guid entry)
    {
        _steps.Add(new PlanStep { Delete = JsonValue.Create(entry.ToString()) });
        return this;
    }

    public PlanBuilder Unpublish(Guid entry)
    {
        _steps.Add(new PlanStep { Unpublish = JsonValue.Create(entry.ToString()) });
        return this;
    }

    /// <summary>Publishes the plan's changeset once every step is written (the atomic step).</summary>
    public PlanBuilder Publish(bool publish = true)
    {
        _publish = publish;
        return this;
    }

    /// <summary>The plan document (docs/spec/08-agents.md#plans).</summary>
    public PlanDocument Build() => new()
    {
        Namespace = Namespace,
        Changeset = new PlanChangeset { Title = Title },
        Steps = [.. _steps],
        Publish = _publish,
    };

    private ContentTypeInfo<T> Info<T>() where T : class =>
        _model.Find<T>() ?? throw new ArgumentException($"{typeof(T).Name} isn't a content type of this model.");

    /// <summary>
    /// An instance's fields as the plan writes them: retired fields left out (they are read-only), and components
    /// given keys derived from the step's key, so applying the plan again finds them unchanged.
    /// </summary>
    private JsonObject Fields<T>(ContentTypeInfo<T> info, T value, string key) where T : class
    {
        var fields = info.ToFields(value);
        _schema ??= Schema.ContentSchema.From(_model);
        if (_schema.FindType(info.Key) is { } type)
        {
            foreach (var retired in type.Fields.Where(f => f.Retired))
            {
                fields.Remove(retired.Key);
            }
        }
        PlanValues.AssignKeys(fields, key);
        return fields;
    }
}

/// <summary>Typed changes to one entry's fields: <c>plan.Set(a => a.Name, "Kari")</c>.</summary>
public sealed class EntryPlan<T> where T : class
{
    private readonly ContentModel _model;

    internal EntryPlan(ContentModel model) => _model = model;

    internal JsonObject Changes { get; } = [];

    /// <summary>Sets a field (a property of <typeparamref name="T"/>) to a value, written in its wire form.</summary>
    public EntryPlan<T> Set<TValue>(Expression<Func<T, TValue>> field, TValue value)
    {
        Changes[PlanValues.KeyOf(field)] = PlanValues.ToJson(value, _model);
        return this;
    }

    /// <summary>Sets every field from an instance (for plain objects and whole replacements).</summary>
    public EntryPlan<T> Replace(T value)
    {
        var info = _model.Find<T>() ?? throw new ArgumentException($"{typeof(T).Name} isn't a content type of this model.");
        foreach (var (key, node) in info.ToFields(value))
        {
            Changes[key] = node?.DeepClone();
        }
        return this;
    }
}

/// <summary>Writing typed values as plan field values, without reflection over model types.</summary>
public static class PlanValues
{
    /// <summary>The field key of a property selector: the property's name in camelCase, the manifest's rule.</summary>
    public static string KeyOf<T, TValue>(Expression<Func<T, TValue>> field)
    {
        var body = field.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : field.Body;
        if (body is not MemberExpression { Expression: ParameterExpression } member)
        {
            throw new ArgumentException("Select a field of the entry, such as a => a.Name.", nameof(field));
        }
        return JsonNamingPolicy.CamelCase.ConvertName(member.Member.Name);
    }

    /// <summary>A value in its wire form: primitives, dates and times, enums, slugs, rich text, references, links, components and lists of them.</summary>
    public static JsonNode? ToJson(object? value, ContentModel model) => value switch
    {
        null => null,
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        decimal m => FieldJson.FromDecimal(m),
        DateOnly date => FieldJson.FromDate(date),
        TimeOnly time => FieldJson.FromTime(time),
        DateTimeOffset instant => FieldJson.FromInstant(instant),
        Slug slug => FieldJson.FromSlug(slug),
        GeoPoint geo => FieldJson.FromGeo(geo),
        JsonElement json => FieldJson.FromJson(json),
        JsonNode node => node.DeepClone(),
        RichText text => text.ToJson(),
        Link link => FieldJson.FromLink(link),
        Enum member => JsonValue.Create(EnumKey(member)),
        IEntryReference reference => new JsonObject { ["id"] = reference.Id.ToString() },
        IComponentValue component => Component(component, model),
        IEnumerable items => new JsonArray([.. items.Cast<object?>().Select(i => ToJson(i, model))]),
        _ => throw new NotSupportedException($"A {value.GetType().Name} can't be set on its own; use Replace with the whole entry."),
    };

    /// <summary>A scalar's wire form (<see cref="ToJson"/>) as <typeparamref name="T"/>; false for an enum member <typeparamref name="T"/> doesn't have.</summary>
    internal static bool TryRead<T>(JsonNode value, [MaybeNullWhen(false)] out T read)
    {
        object? result = null;
        if (typeof(T).IsEnum)
        {
            var key = value.GetValue<string>();
            result = Enum.GetNames(typeof(T)).Select(name => (Enum)Enum.Parse(typeof(T), name)).FirstOrDefault(member => EnumKey(member) == key);
        }
        else
        {
            result = typeof(T) == typeof(string) ? FieldJson.ItemString(value)
                : typeof(T) == typeof(bool) ? FieldJson.ItemBoolean(value)
                : typeof(T) == typeof(int) ? FieldJson.ItemInt32(value)
                : typeof(T) == typeof(long) ? FieldJson.ItemInt64(value)
                : typeof(T) == typeof(double) ? FieldJson.ItemDouble(value)
                : typeof(T) == typeof(decimal) ? FieldJson.ItemDecimal(value)
                : typeof(T) == typeof(DateOnly) ? FieldJson.ItemDate(value)
                : typeof(T) == typeof(TimeOnly) ? FieldJson.ItemTime(value)
                : typeof(T) == typeof(DateTimeOffset) ? FieldJson.ItemInstant(value)
                : typeof(T) == typeof(Slug) ? new Slug(FieldJson.ItemString(value))
                : throw new NotSupportedException($"Values can't be read as {typeof(T).Name}.");
        }
        read = result is null ? default : (T)result;
        return result is not null;
    }

    /// <summary>An enum member's key, by the manifest's rule: its <c>[EnumKey]</c>, else its name in camelCase.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Trimming keeps the fields of an enum type that is used.")]
    private static string EnumKey(Enum member)
    {
        var name = member.ToString();
        return member.GetType().GetField(name)?.GetCustomAttribute<EnumKeyAttribute>()?.Key ?? JsonNamingPolicy.CamelCase.ConvertName(name);
    }

    private static JsonObject Component(IComponentValue component, ContentModel model)
    {
        var instanceType = component.Instance?.GetType() ?? component.SharedType;
        var info = model.Types.FirstOrDefault(t => t.ClrType == instanceType)
            ?? throw new NotSupportedException($"{instanceType?.Name} isn't a component type of this model.");
        var result = new JsonObject { ["key"] = component.Key, ["type"] = info.Key };
        if (component.SharedEntryId is { } shared)
        {
            result["ref"] = shared.ToString();
        }
        else
        {
            result["fields"] = info.ToFields(component.Instance!);
        }
        return result;
    }

    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>Gives components (and items of plain-object lists) without a key one derived from <paramref name="seed"/> and their position.</summary>
    public static void AssignKeys(JsonNode? node, string seed)
    {
        switch (node)
        {
            case JsonArray items:
                for (var i = 0; i < items.Count; i++)
                {
                    if (items[i] is JsonObject item && item.ContainsKey("fields") && item["key"] is null)
                    {
                        item["key"] = Key($"{seed}/{i}");
                    }
                    AssignKeys(items[i], $"{seed}/{i}");
                }
                break;
            case JsonObject obj:
                foreach (var (key, child) in obj.ToList())
                {
                    if (child is JsonObject single && single.ContainsKey("fields") && single.ContainsKey("type") && single["key"] is null)
                    {
                        single["key"] = Key($"{seed}/{key}");
                    }
                    AssignKeys(child, $"{seed}/{key}");
                }
                break;
        }
    }

    private static string Key(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var key = new char[4];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = Alphabet[hash[i] % Alphabet.Length];
        }
        return new string(key);
    }
}

/// <summary>The namespaces deterministic ids are derived in when a plan doesn't name its own.</summary>
public static class PlanNamespaces
{
    /// <summary>Plans named only by their title.</summary>
    public static readonly Guid Titles = new("6f1c2a8e-0b7d-4e7a-9a3e-2c1f0d9b8a7c");

    /// <summary>Content migrations: their changesets are UUIDv5(this, migration id).</summary>
    public static readonly Guid Migrations = new("0c9e4b7a-3d21-4f58-8a6b-5e2d1f0a9c34");
}
