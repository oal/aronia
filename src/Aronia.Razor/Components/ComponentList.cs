using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Aronia.Razor;

/// <summary>
/// The components of a component field, each rendered by its <see cref="ComponentView{T}"/>:
/// <c>&lt;ComponentList Items="Entry.Sections" Field="sections" /&gt;</c>. One without a view is left out, with a warning in the log.
/// A shared component's view addresses its fields in its own entry (in the locale it was read in), wherever it is placed.
/// </summary>
public sealed class ComponentList : ComponentBase
{
    [Inject]
    internal SiteRequest Request { get; set; } = null!;

    [Inject]
    internal TemplateMap Map { get; set; } = null!;

    [CascadingParameter]
    internal EditScope? Scope { get; set; }

    [CascadingParameter]
    internal JsonLdScope? JsonLdScope { get; set; }

    /// <summary>The field's value.</summary>
    [Parameter, EditorRequired]
    public IEnumerable<IComponentValue>? Items { get; set; }

    /// <summary>
    /// The field the components are in (<c>nameof(Entry.Sections)</c> or <c>"sections"</c>), so their fields can be edited on the
    /// page. Without it embedded ones are only shown; shared ones are addressed in their own entries either way.
    /// </summary>
    [Parameter]
    public string? Field { get; set; }

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        foreach (var item in Items ?? [])
        {
            ViewOf.Render(builder, Map, item.Instance, item.Key, ViewOf.ScopeOf(Scope, Field, item.Key, item.SharedEntryId, item.SharedLocale), JsonLdScope ?? Request.JsonLdRoot);
        }
    }
}

/// <summary>The component of a field that holds one, rendered by its <see cref="ComponentView{T}"/>: <c>&lt;ComponentItem Value="Entry.FactBox" Field="factBox" /&gt;</c>. Nothing when there is none.</summary>
public sealed class ComponentItem : ComponentBase
{
    [Inject]
    internal SiteRequest Request { get; set; } = null!;

    [Inject]
    internal TemplateMap Map { get; set; } = null!;

    [CascadingParameter]
    internal EditScope? Scope { get; set; }

    [CascadingParameter]
    internal JsonLdScope? JsonLdScope { get; set; }

    /// <summary>The field's value.</summary>
    [Parameter, EditorRequired]
    public IComponentValue? Value { get; set; }

    /// <summary>The field the component is in, as <see cref="ComponentList.Field"/>.</summary>
    [Parameter]
    public string? Field { get; set; }

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder) =>
        ViewOf.Render(builder, Map, Value?.Instance, Value?.Key, ViewOf.ScopeOf(Scope, Field, null, Value?.SharedEntryId, Value?.SharedLocale), JsonLdScope ?? Request.JsonLdRoot);
}

internal static class ViewOf
{
    /// <summary>
    /// Where a component's fields are addressed: a shared one's in its own entry (from its root, in the locale its document
    /// was read in, else the page's), an embedded one's at its place in the field (<paramref name="key"/> for an item of a
    /// list); none for an embedded one without a field or outside an entry.
    /// </summary>
    public static EditScope? ScopeOf(EditScope? scope, string? field, string? key, Guid? shared, string? sharedLocale)
    {
        if (shared is { } entry)
        {
            return (sharedLocale ?? scope?.Locale) is { } locale ? new EditScope(entry, locale, "", scope?.Hints) : null;
        }
        return field is null ? null : scope?.Inside(field, key);
    }

    /// <summary>
    /// Renders a component with its view, whose fields are addressed in <paramref name="scope"/>; nothing for one that isn't
    /// there or has no view. With a <paramref name="jsonLdScope"/>, the view's structured data is a child of it and comes in
    /// the same document order as the view.
    /// </summary>
    public static void Render(RenderTreeBuilder builder, TemplateMap map, object? component, string? key, EditScope? scope, JsonLdScope? jsonLdScope = null)
    {
        if (component is null || map.ViewFor(component.GetType()) is not { } view)
        {
            return;
        }
        var ownJsonLd = jsonLdScope is null ? null : new JsonLdScope(jsonLdScope);
        builder.OpenComponent<CascadingValue<EditScope?>>(0);
        builder.SetKey(key);
        builder.AddComponentParameter(1, nameof(CascadingValue<>.Value), scope);
        builder.AddComponentParameter(2, nameof(CascadingValue<>.IsFixed), true);
        builder.AddComponentParameter(3, nameof(CascadingValue<>.ChildContent), (RenderFragment)(content =>
        {
            content.OpenComponent<CascadingValue<JsonLdScope?>>(0);
            content.AddComponentParameter(1, nameof(CascadingValue<>.Value), ownJsonLd);
            content.AddComponentParameter(2, nameof(CascadingValue<>.IsFixed), true);
            content.AddComponentParameter(3, nameof(CascadingValue<>.ChildContent), (RenderFragment)(inner =>
            {
                inner.OpenComponent(0, view);
                inner.AddComponentParameter(1, nameof(ComponentView<>.Value), component);
                inner.AddComponentParameter(2, nameof(ComponentView<>.Key), key);
                inner.CloseComponent();
            }));
            content.CloseComponent();
        }));
        builder.CloseComponent();
    }
}
