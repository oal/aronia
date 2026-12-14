using System.Reflection;

namespace Aronia.Reading;

/// <summary>An include declared for a model type: a path of property names to a reference to read whole.</summary>
/// <param name="Model">The entry type or component type (or an interface several have) the path starts at.</param>
/// <param name="Path">Property names, each a level deeper.</param>
public sealed record DeclaredInclude(Type Model, IReadOnlyList<string> Path);

/// <summary>
/// The includes a front end declares for its model types: what its templates need of the entries they render, and its
/// component views of their components. An entry type's apply to the entry a read asks for; a component type's apply to
/// its components in that entry (and in every item of a list), however deep they are nested. They don't apply inside an
/// included entry, whose own references are named by a longer path. Make one when the templates are known and keep it:
/// reads reuse what is worked out from it.
/// </summary>
public sealed class ReadIncludes
{
    /// <summary>Nothing is included: every reference has its title and URL only.</summary>
    public static ReadIncludes None { get; } = new([]);

    public ReadIncludes(IEnumerable<DeclaredInclude> declared)
    {
        ArgumentNullException.ThrowIfNull(declared);
        Declared = [.. declared];
    }

    public IReadOnlyList<DeclaredInclude> Declared { get; }

    /// <summary>The classes that render model types, when the includes came from them: what a missing include's message names.</summary>
    private IReadOnlyList<(Type Model, Type Renderer)> Renderers { get; init; } = [];

    /// <summary>The includes of <see cref="IncludeAttribute"/>s on classes that render model types.</summary>
    /// <param name="renderers">Each class with the model type it renders.</param>
    public static ReadIncludes From(IEnumerable<(Type Model, Type Renderer)> renderers)
    {
        ArgumentNullException.ThrowIfNull(renderers);
        var list = renderers.ToList();
        return new ReadIncludes(list.SelectMany(r => r.Renderer.GetCustomAttributes<IncludeAttribute>(inherit: true).Select(i => new DeclaredInclude(r.Model, i.Path))))
        {
            Renderers = list,
        };
    }

    /// <summary>
    /// The C# name of the class that renders <paramref name="model"/> (a template or a component view), by the Razor front
    /// end's rule: its own, else the one for the nearest interface or base type it has; null when none does, or when two
    /// are equally near.
    /// </summary>
    internal string? RendererOf(Type model)
    {
        var fit = Renderers.Where(r => r.Model.IsAssignableFrom(model)).ToList();
        var nearest = fit.Where(r => !fit.Any(o => o.Model != r.Model && r.Model.IsAssignableFrom(o.Model))).Select(r => r.Renderer).Distinct().ToList();
        return nearest.Count == 1 ? nearest[0].Name : null;
    }

    internal IEnumerable<IReadOnlyList<string>> For(Type model) => Declared.Where(d => d.Model.IsAssignableFrom(model)).Select(d => d.Path);
}
