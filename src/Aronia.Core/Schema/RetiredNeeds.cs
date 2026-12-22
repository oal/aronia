namespace Aronia.Schema;

/// <summary>
/// Retired fields that new content can't do without: a page whose route pattern takes a segment from one or is mounted by one can't be
/// published without its value, and a singleton can't be created without its key, but nobody can set a retired field. The generator warns
/// of it when a model is built (ARN0040); a schema plan says it in the steps that make it so, for a manifest that came another way or
/// a warning that was silenced. It isn't refused: entries that have the value go on as they were.
/// </summary>
internal static class RetiredNeeds
{
    /// <summary>A retired field, the type that needs it, and what that holds back.</summary>
    private sealed record Need(ContentTypeSchema Holder, FieldSchema Field, ContentTypeSchema NeededBy, string Consequence);

    /// <summary>What retiring this field holds back, to add to a step's description; empty for nothing.</summary>
    public static string OfField(ContentSchema schema, ContentTypeSchema holder, FieldSchema field) =>
        Text(schema.Types.SelectMany(t => Find(schema, t)).Where(n => n.Holder == holder && n.Field == field));

    /// <summary>What the retired fields its route pattern needs hold back of a type, to add to a step's description; empty for nothing.</summary>
    public static string OfRoute(ContentSchema schema, ContentTypeSchema type) => Text(Route(schema, type));

    /// <summary>What a retired key holds back of a keyed singleton, to add to a step's description; empty for nothing.</summary>
    public static string OfSingleton(ContentTypeSchema type) => Text(Singleton(type));

    /// <summary>What every retired field a type needs holds back, to add to a step's description; empty for nothing.</summary>
    public static string OfType(ContentSchema schema, ContentTypeSchema type) => Text(Find(schema, type));

    private static string Text(IEnumerable<Need> needs) =>
        string.Concat(needs.Select(n => $". '{n.Holder.Key}.{n.Field.Key}' is retired, so nobody can set it: {n.Consequence}"));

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
                        yield return new Need(type, own, type, $"the route pattern of '{type.Key}' uses it, so its pages without a value, new ones included, can't be published");
                    }
                    foreach (var target in token.Kind == RouteTokenKind.Reference ? type.FindField(token.Field!)?.Targets ?? [] : [])
                    {
                        if (schema.FindType(target) is { Retired: false } referenced && referenced.FindField(token.TargetField!) is { Retired: true } segment)
                        {
                            yield return new Need(referenced, segment, type,
                                $"the route pattern of '{type.Key}' takes a segment from it, so its pages that refer to a '{referenced.Key}' without a value, new ones included, can't be published");
                        }
                    }
                    break;
                case RouteTokenKind.Mount:
                    if (schema.FindType(token.SettingsType!) is { } settings && settings.FindField(token.Field!) is { Retired: true } mount)
                    {
                        yield return new Need(settings, mount, type, $"the pages of '{type.Key}' are mounted under the page it points to, so none can be published in a site where it is empty");
                    }
                    break;
            }
        }
    }

    private static IEnumerable<Need> Singleton(ContentTypeSchema type)
    {
        if (!type.Retired && type.SingletonKey is { } key && type.FindField(key) is { Retired: true } field)
        {
            yield return new Need(type, field, type, $"it is the key of the singleton '{type.Key}', so no new one can be created");
        }
    }
}
