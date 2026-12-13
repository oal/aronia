using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Aronia.Razor;

/// <summary>
/// The components of a component field, each rendered by its <see cref="ComponentView{T}"/>:
/// <c>&lt;ComponentList Items="Entry.Sections" Field="sections" /&gt;</c>. One without a view is left out, with a warning in the log.
/// </summary>
public sealed class ComponentList : ComponentBase
{
    [Inject]
    internal TemplateMap Map { get; set; } = null!;

    [CascadingParameter]
    internal EditScope? Scope { get; set; }

    /// <summary>The field's value.</summary>
    [Parameter, EditorRequired]
    public IEnumerable<IComponentValue>? Items { get; set; }

    /// <summary>The field the components are in (<c>nameof(Entry.Sections)</c> or <c>"sections"</c>), so their fields can be edited on the page. Without it they are only shown.</summary>
    [Parameter]
    public string? Field { get; set; }

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        foreach (var item in Items ?? [])
        {
            ViewOf.Render(builder, Map, item.Instance, item.Key, Field is null || item.SharedEntryId is not null ? null : Scope?.Inside(Field, item.Key));
        }
    }
}

/// <summary>The component of a field that holds one, rendered by its <see cref="ComponentView{T}"/>: <c>&lt;ComponentItem Value="Entry.FactBox" Field="factBox" /&gt;</c>. Nothing when there is none.</summary>
public sealed class ComponentItem : ComponentBase
{
    [Inject]
    internal TemplateMap Map { get; set; } = null!;

    [CascadingParameter]
    internal EditScope? Scope { get; set; }

    /// <summary>The field's value.</summary>
    [Parameter, EditorRequired]
    public IComponentValue? Value { get; set; }

    /// <summary>The field the component is in, as <see cref="ComponentList.Field"/>.</summary>
    [Parameter]
    public string? Field { get; set; }

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder) =>
        ViewOf.Render(builder, Map, Value?.Instance, Value?.Key, Field is null || Value?.SharedEntryId is not null ? null : Scope?.Inside(Field, null));
}

internal static class ViewOf
{
    /// <summary>Renders a component with its view, whose fields are addressed in <paramref name="scope"/>; nothing for one that isn't there or has no view.</summary>
    public static void Render(RenderTreeBuilder builder, TemplateMap map, object? component, string? key, EditScope? scope)
    {
        if (component is null || map.ViewFor(component.GetType()) is not { } view)
        {
            return;
        }
        builder.OpenComponent<CascadingValue<EditScope?>>(0);
        builder.SetKey(key);
        builder.AddComponentParameter(1, nameof(CascadingValue<>.Value), scope);
        builder.AddComponentParameter(2, nameof(CascadingValue<>.IsFixed), true);
        builder.AddComponentParameter(3, nameof(CascadingValue<>.ChildContent), (RenderFragment)(content =>
        {
            content.OpenComponent(0, view);
            content.AddComponentParameter(1, nameof(ComponentView<>.Value), component);
            content.AddComponentParameter(2, nameof(ComponentView<>.Key), key);
            content.CloseComponent();
        }));
        builder.CloseComponent();
    }
}
