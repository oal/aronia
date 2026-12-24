using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using System.Text.Json.Nodes;

namespace Aronia.Razor;

/// <summary>
/// A component of the site alone (<see cref="SiteFragmentResult{TComponent}"/>): what <see cref="PageView"/> does for it, without
/// the document, the layout, the head or the preview's overlay, which the page it is loaded into has.
/// </summary>
internal sealed class FragmentView : ComponentBase
{
    [Inject]
    internal SiteRequest Request { get; set; } = null!;

    [Inject]
    internal NavigationManager Navigation { get; set; } = null!;

    /// <inheritdoc/>
    protected override void OnInitialized() => Navigation.OnNotFound += (_, _) => Request.NothingFound = true;

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        var (component, parameters) = Request.Body;
        builder.OpenComponent<CascadingValue<EditScope?>>(0);
        builder.AddComponentParameter(1, nameof(CascadingValue<>.Value), Request.Page is { } page ? new EditScope(page.Page.Id, page.Page.Locale, "", page.Page.Document["sys"]?["hints"] as JsonObject) : null);
        builder.AddComponentParameter(2, nameof(CascadingValue<>.IsFixed), true);
        builder.AddComponentParameter(3, nameof(CascadingValue<>.ChildContent), (RenderFragment)(content =>
        {
            content.OpenComponent(0, component);
            foreach (var (name, value) in parameters)
            {
                content.AddComponentParameter(1, name, value);
            }
            content.CloseComponent();
        }));
        builder.CloseComponent();
    }
}
