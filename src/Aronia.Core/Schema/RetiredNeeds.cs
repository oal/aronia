namespace Aronia.Schema;

/// <summary>
/// Retired fields and types that new content can't do without: a page whose route pattern takes a segment from a field or is mounted by
/// one can't be published without its value, and a singleton can't be created without its key, but nobody can set a retired field; nor
/// can anybody create the settings a collection is mounted by, or the entry its pattern refers to, when the type is retired. The
/// generator warns of it when a model is built (ARN0040); a schema plan says it in the steps that make it so, for a manifest that came
/// another way or a warning that was silenced. It isn't refused: entries that have what they need go on as they were.
/// <para>The rule is written twice: its twin is <c>ModelResolver.CheckRetired</c> in Aronia.Generators, which can't reference the core.
/// A change to one is a change to both; the ARN0040 theories in <c>ModelGeneratorTests</c> run both over the same models.</para>
/// </summary>
internal static class RetiredNeeds
{
    /// <summary>A retired field of a type, or the retired type itself (no field), and what it holds back.</summary>
    private sealed record Need(ContentTypeSchema Holder, FieldSchema? Field, string Consequence);

    /// <summary>What retiring this field holds back, to add to a step's description; empty for nothing.</summary>
    public static string OfField(ContentSchema schema, ContentTypeSchema holder, FieldSchema field) =>
        Text(schema.Types.SelectMany(t => Find(schema, t)).Where(n => n.Holder == holder && n.Field == field));

    /// <summary>What retiring this type holds back of others, to add to a step's description; empty for nothing.</summary>
    public static string OfRetiredType(ContentSchema schema, ContentTypeSchema type) =>
        Text(schema.Types.SelectMany(t => Route(schema, t)).Where(n => n.Holder == type && n.Field is null));

    /// <summary>What the retired fields and types its route pattern needs hold back of a type, to add to a step's description; empty for nothing.</summary>
    public static string OfRoute(ContentSchema schema, ContentTypeSchema type) => Text(Route(schema, type));

    /// <summary>What a retired key holds back of a keyed singleton, to add to a step's description; empty for nothing.</summary>
    public static string OfSingleton(ContentTypeSchema type) => Text(Singleton(type));

    /// <summary>What every retired field and type a type needs holds back, to add to a step's description; empty for nothing.</summary>
    public static string OfType(ContentSchema schema, ContentTypeSchema type) => Text(Find(schema, type));

    private static string Text(IEnumerable<Need> needs) =>
        string.Concat(needs.Select(n => n.Field is { } field
            ? $". '{n.Holder.Key}.{field.Key}' is retired, so nobody can set it: {n.Consequence}"
            : $". '{n.Holder.Key}' is retired, so nobody can create one: {n.Consequence}"));

    private static IEnumerable<Need> Find(ContentSchema schema, ContentTypeSchema type) => Route(schema, type).Concat(Singleton(type));

    private static IEnumerable<Need> Route(ContentSchema schema, ContentTypeSchema type)
    {
        if (type.Retired || type.Route is not { } route)
        {
            yield break; // a retired type gets no new entries, so it needs nothing
        }
        // A date can be more than one segment.
        foreach (var token in route.Tokens.DistinctBy(t => (t.Kind, t.Field)))
        {
            switch (token.Kind)
            {
                case RouteTokenKind.Field or RouteTokenKind.Reference:
                    if (type.FindField(token.Field!) is { Retired: true } own)
                    {
                        yield return new Need(type, own, $"the route pattern of '{type.Key}' uses it, so its pages without a value, new ones included, can't be published");
                    }
                    if (token.Kind == RouteTokenKind.Field)
                    {
                        break;
                    }
                    foreach (var retired in AllRetired(schema, type.FindField(token.Field!)))
                    {
                        yield return new Need(retired, null,
                            $"the route pattern of '{type.Key}' takes a segment from the entry '{token.Field}' points to, which can only be of a retired type, so its pages can't be published without one that exists already");
                    }
                    foreach (var target in type.FindField(token.Field!)?.Targets ?? [])
                    {
                        if (schema.FindType(target) is { Retired: false } referenced && referenced.FindField(token.TargetField!) is { Retired: true } segment)
                        {
                            yield return new Need(referenced, segment,
                                $"the route pattern of '{type.Key}' takes a segment from it, so its pages that refer to a '{referenced.Key}' without a value, new ones included, can't be published");
                        }
                    }
                    break;
                case RouteTokenKind.Mount:
                    if (schema.FindType(token.SettingsType!) is not { } settings)
                    {
                        break;
                    }
                    if (settings.Retired)
                    {
                        yield return new Need(settings, null, $"the pages of '{type.Key}' are mounted under the page its '{token.Field}' points to, so none can be published in a site without one");
                        break;
                    }
                    if (settings.FindField(token.Field!) is { Retired: true } mount)
                    {
                        yield return new Need(settings, mount, $"the pages of '{type.Key}' are mounted under the page it points to, so none can be published in a site where it is empty");
                    }
                    foreach (var retired in AllRetired(schema, settings.FindField(token.Field!)))
                    {
                        yield return new Need(retired, null,
                            $"the pages of '{type.Key}' are mounted under the page '{settings.Key}.{token.Field}' points to, which can only be of a retired type, so none can be published in a site without one that exists already");
                    }
                    break;
            }
        }
    }

    /// <summary>The types a reference can point to when every one of them is retired, so it can't point to anything new; else none.</summary>
    internal static IReadOnlyList<ContentTypeSchema> AllRetired(ContentSchema schema, FieldSchema? reference)
    {
        var targets = (reference?.Targets ?? []).Select(schema.FindType).OfType<ContentTypeSchema>().ToList();
        return targets.TrueForAll(t => t.Retired) ? targets : [];
    }

    private static IEnumerable<Need> Singleton(ContentTypeSchema type)
    {
        if (!type.Retired && type.SingletonKey is { } key && type.FindField(key) is { Retired: true } field)
        {
            yield return new Need(type, field, $"it is the key of the singleton '{type.Key}', so no new one can be created");
        }
    }
}
