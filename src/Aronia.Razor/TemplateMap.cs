using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.Webhooks;

[assembly: MetadataUpdateHandler(typeof(Aronia.Razor.TemplateReload))]

namespace Aronia.Razor;

/// <summary>Hot reload calls this after it changed the running code, so a template added under <c>dotnet watch</c> is found.</summary>
internal static class TemplateReload
{
    private static int s_version;
    private static readonly ConcurrentDictionary<Type, byte> s_updated = new();

    public static int Version => Volatile.Read(ref s_version);

    /// <summary>The types reloaded so far, which an assembly may not list.</summary>
    public static IEnumerable<Type> Updated => s_updated.Keys;

    internal static void UpdateApplication(Type[]? types)
    {
        foreach (var type in types ?? [])
        {
            s_updated[type] = 0;
        }
        Interlocked.Increment(ref s_version);
    }
}

/// <summary>
/// Which Razor component renders each page type and component type: the classes that inherit <see cref="PageTemplate{T}"/>
/// and <see cref="ComponentView{T}"/>, found once and again after a hot reload.
/// </summary>
internal sealed partial class TemplateMap(RazorSiteOptions options, SchemaRegistry registry, IEnumerable<PackageViews> packages, ILogger<TemplateMap> logger)
{
    /// <summary>What the site's assemblies hold at one moment.</summary>
    internal sealed record Found(int Version, IReadOnlyDictionary<Type, Type> Templates, IReadOnlyDictionary<Type, Type> Views, Type? NotFound, Type? Error, IReadOnlySet<Type> Without)
    {
        public required ReadIncludes Includes { get; init; }
    }

    /// <summary>A view a class declares, and whether its assembly is a package's.</summary>
    private sealed record Renderer(Type Model, Type Component, bool Package)
    {
        public string Describe() => $"{Component.FullName} in {Component.Assembly.GetName().Name}";
    }

    private readonly ConcurrentDictionary<Type, byte> _warned = new();
    private volatile Found? _found;

    public Found Current
    {
        get
        {
            var version = TemplateReload.Version;
            if (_found is not { } found || found.Version != version)
            {
                _found = found = Find(version);
            }
            return found;
        }
    }

    /// <summary>The template for a page type, or null.</summary>
    public Type? TemplateFor(Type page) => Current.Templates.GetValueOrDefault(page);

    /// <summary>The view for a component type, or null with a warning (once per type) where the site hasn't said it needs none.</summary>
    public Type? ViewFor(Type component)
    {
        var found = Current;
        if (found.Views.TryGetValue(component, out var view))
        {
            return view;
        }
        if (!found.Without.Contains(component) && _warned.TryAdd(component, 0))
        {
            NoView(component.Name);
        }
        return null;
    }

    /// <summary>The model's types that nothing renders, for a warning at startup.</summary>
    public (IReadOnlyList<Type> Pages, IReadOnlyList<Type> Components) Missing()
    {
        var found = Current;
        return ([.. Model(typeof(IPage)).Where(t => !found.Templates.ContainsKey(t) && !found.Without.Contains(t))],
            [.. Model(typeof(IComponent)).Where(t => !found.Views.ContainsKey(t) && !found.Without.Contains(t))]);
    }

    private IEnumerable<Type> Model(Type kind) =>
        registry.Model.Types.Select(t => t.ClrType).Where(t => kind.IsAssignableFrom(t) && t.Assembly != typeof(IPage).Assembly);

    private Found Find(int version)
    {
        var siteAssemblies = options.Assemblies.Distinct().ToList();
        var registeredAssemblies = packages.Select(p => p.Assembly).Distinct().ToList();
        var packageAssemblies = registeredAssemblies.Except(siteAssemblies).ToList();
        RefusePackageTemplates(registeredAssemblies.SelectMany(a => a.GetTypes()).Where(Usable));
        var allSiteTypes = siteAssemblies.SelectMany(a => a.GetTypes()).Concat(TemplateReload.Updated.Where(t => siteAssemblies.Contains(t.Assembly))).Distinct().ToList();
        var siteTypes = allSiteTypes.Where(Usable).ToList();
        var allPackageTypes = packageAssemblies.SelectMany(a => a.GetTypes()).Distinct().ToList();
        var packageTypes = allPackageTypes.Where(Usable).ToList();
        var templates = siteTypes.Select(t => (Model: ModelOf(t, typeof(PageTemplate<>)), Component: t)).Where(t => t.Model is not null).Select(t => (t.Model!, t.Component)).ToList();
        var siteViews = siteTypes.Select(t => (Model: ModelOf(t, typeof(ComponentView<>)), Component: t)).Where(t => t.Model is not null)
            .Select(t => new Renderer(t.Model!, t.Component, Package: false)).ToList();
        var packageViews = packageTypes.Select(t => (Model: ModelOf(t, typeof(ComponentView<>)), Component: t)).Where(t => t.Model is not null)
            .Select(t => new Renderer(t.Model!, t.Component, Package: true)).ToList();
        var views = MatchViews(siteViews, packageViews, out var includeViews);
        return new Found(version, Match(typeof(IPage), templates, "templates"), views,
            Only(siteTypes, typeof(NotFoundTemplate)), Only(siteTypes, typeof(ErrorTemplate)),
            siteAssemblies.Concat(registeredAssemblies).Distinct().SelectMany(a => a.GetCustomAttributes<WithoutViewAttribute>()).SelectMany(a => a.Types).ToHashSet())
        {
            Includes = ReadIncludes.From(templates.Concat(includeViews.Select(r => (r.Model, r.Component)))),
        };
    }

    private static bool Usable(Type type) => type is { IsAbstract: false, IsGenericTypeDefinition: false };

    private static void RefusePackageTemplates(IEnumerable<Type> types)
    {
        foreach (var type in types)
        {
            var what = ModelOf(type, typeof(PageTemplate<>)) is not null ? "a page template"
                : typeof(NotFoundTemplate).IsAssignableFrom(type) ? "a not-found template"
                : typeof(ErrorTemplate).IsAssignableFrom(type) ? "an error template"
                : null;
            if (what is not null)
            {
                throw new InvalidOperationException($"Aronia: {type.FullName} in {type.Assembly.GetName().Name} is {what}. A package brings component views only.");
            }
        }
    }

    private static string Describe(IEnumerable<Renderer> renderers) =>
        string.Join(" and ", renderers.Select(r => r.Describe()).Order(StringComparer.Ordinal));

    private Dictionary<Type, Type> MatchViews(List<Renderer> siteViews, List<Renderer> packageViews, out List<Renderer> includeViews)
    {
        var anyPackages = packageViews.Count > 0;
        foreach (var twice in siteViews.GroupBy(r => r.Model).Where(g => g.Count() > 1))
        {
            throw new InvalidOperationException(anyPackages
                ? $"Aronia: {Describe(twice)} are both component views for {twice.Key.Name}. Keep one. A view in the site replaces a package's."
                : $"Aronia: {string.Join(" and ", twice.Select(r => r.Component.FullName).Order(StringComparer.Ordinal))} are both component views for {twice.Key.Name}. Keep one.");
        }
        var siteModels = siteViews.Select(r => r.Model).ToHashSet();
        foreach (var group in packageViews.GroupBy(r => r.Model).Where(g => !siteModels.Contains(g.Key) && g.Count() > 1))
        {
            throw new InvalidOperationException($"Aronia: {Describe(group)} are both component views for {group.Key.Name}. Keep one. A view in the site replaces a package's.");
        }
        var effective = siteViews.Concat(packageViews.Where(r => !siteModels.Contains(r.Model))).ToList();
        var map = new Dictionary<Type, Type>();
        foreach (var type in registry.Model.Types.Select(t => t.ClrType).Where(typeof(IComponent).IsAssignableFrom))
        {
            var fit = effective.Where(r => r.Model.IsAssignableFrom(type)).ToList();
            var nearest = fit.Where(r => !fit.Any(o => o.Model != r.Model && r.Model.IsAssignableFrom(o.Model))).ToList();
            if (nearest.Count > 1)
            {
                throw new InvalidOperationException(anyPackages
                    ? $"Aronia: {Describe(nearest)} could both render {type.Name}. Add one for {type.Name} itself. A view in the site replaces a package's."
                    : $"Aronia: {string.Join(" and ", nearest.Select(r => r.Component.FullName).Order(StringComparer.Ordinal))} could both render {type.Name}. Add one for {type.Name} itself.");
            }
            if (nearest.Count == 1)
            {
                map[type] = nearest[0].Component;
            }
        }
        includeViews = anyPackages ? [.. effective.Where(r => map.Values.Contains(r.Component))] : siteViews;
        return map;
    }

    /// <summary>The model type a component renders, when it inherits <paramref name="renderer"/> of one.</summary>
    private static Type? ModelOf(Type type, Type renderer)
    {
        for (var at = type.BaseType; at is not null; at = at.BaseType)
        {
            if (at.IsGenericType && at.GetGenericTypeDefinition() == renderer)
            {
                return at.GetGenericArguments()[0];
            }
        }
        return null;
    }

    /// <summary>For each of the model's types, its own renderer, else the one for the nearest interface or base type it has.</summary>
    private Dictionary<Type, Type> Match(Type kind, List<(Type Model, Type Component)> renderers, string what)
    {
        foreach (var twice in renderers.GroupBy(r => r.Model).Where(g => g.Count() > 1))
        {
            throw new InvalidOperationException($"Aronia: {string.Join(" and ", twice.Select(r => r.Component.FullName).Order(StringComparer.Ordinal))} are both {what} for {twice.Key.Name}. Keep one.");
        }
        var map = new Dictionary<Type, Type>();
        foreach (var type in registry.Model.Types.Select(t => t.ClrType).Where(kind.IsAssignableFrom))
        {
            var fit = renderers.Where(r => r.Model.IsAssignableFrom(type)).ToList();
            var nearest = fit.Where(r => !fit.Any(o => o.Model != r.Model && r.Model.IsAssignableFrom(o.Model))).ToList();
            if (nearest.Count > 1)
            {
                throw new InvalidOperationException($"Aronia: {string.Join(" and ", nearest.Select(r => r.Component.FullName).Order(StringComparer.Ordinal))} could both render {type.Name}. Add one for {type.Name} itself.");
            }
            if (nearest.Count == 1)
            {
                map[type] = nearest[0].Component;
            }
        }
        return map;
    }

    private static Type? Only(List<Type> types, Type kind) => types.Where(kind.IsAssignableFrom).ToList() switch
    {
        [] => null,
        [var one] => one,
        var many => throw new InvalidOperationException($"Aronia: {string.Join(" and ", many.Select(t => t.FullName).Order(StringComparer.Ordinal))} both inherit {kind.Name}. Keep one."),
    };

    [LoggerMessage(LogLevel.Warning, "No component view renders {Type}, so pages leave it out: add a Razor component with @inherits ComponentView<{Type}>, or name it in [assembly: WithoutView(typeof({Type}))].")]
    private partial void NoView(string type);
}

/// <summary>
/// Looks at the templates at startup: two for one type, and an include that names no reference, stop the host; a type
/// nothing renders is a warning (its project's analyzer says it at build time).
/// </summary>
internal sealed partial class TemplateCheck(TemplateMap map, IServiceProvider services, ILogger<TemplateMap> logger) : IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<SiteReaders>() is not { } readers)
        {
            // Not a host: something that only sets up a database with its configuration (Aronia.Testing's templates).
            return Task.CompletedTask;
        }
        readers.Check(map.Current.Includes);
        var (pages, components) = map.Missing();
        if (pages.Count + components.Count > 0)
        {
            Missing(string.Join(", ", pages.Select(t => $"PageTemplate<{t.Name}>").Concat(components.Select(t => $"ComponentView<{t.Name}>"))));
        }
        return Task.CompletedTask;
    }

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken) => RunAsync(cancellationToken);

    [LoggerMessage(LogLevel.Warning, "Nothing renders these types of the model: pages of them can't be shown, and components of them are left out. Add Razor components that inherit {Missing}, or name the types in [assembly: WithoutView(…)].")]
    private partial void Missing(string missing);
}
