using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using System.Text.Json.Nodes;

namespace Aronia.Razor;

/// <summary>
/// Where the page goes: <c>&lt;PageView DefaultLayout="typeof(MainLayout)" /&gt;</c> inside <c>&lt;body&gt;</c> in the site's
/// <c>App.razor</c>. It renders the page's template (or the 404, error or app page) in its layout, which is its own
/// <c>@layout</c> or the default one; in a preview it adds the overlay that the admin's preview pane works with.
/// </summary>
public sealed class PageView : ComponentBase
{
    [Inject]
    internal SiteRequest Request { get; set; } = null!;

    [Inject]
    internal NavigationManager Navigation { get; set; } = null!;

    /// <summary>The layout of a page whose component names none.</summary>
    [Parameter]
    public Type? DefaultLayout { get; set; }

    /// <inheritdoc/>
    protected override void OnInitialized() =>
        // Blazor answers this only for an app with a router of its own. The navigation manager lives as long as this render.
        Navigation.OnNotFound += (_, _) => Request.NothingFound = true;

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var (component, parameters) = Request.Body;
        builder.OpenComponent<PageHead>(0);
        builder.AddComponentParameter(1, nameof(PageHead.IsDefault), true);
        builder.CloseComponent();
        builder.OpenComponent<LayoutView>(2);
        builder.AddComponentParameter(3, nameof(LayoutView.Layout), component.GetCustomAttribute<LayoutAttribute>()?.LayoutType ?? DefaultLayout);
        builder.AddComponentParameter(4, nameof(LayoutView.ChildContent), (RenderFragment)(body =>
        {
            body.OpenComponent<CascadingValue<EditScope?>>(0);
            body.AddComponentParameter(1, nameof(CascadingValue<>.Value), Request.Page is { } page ? new EditScope(page.Page.Id, page.Page.Locale, "", page.Page.Document["sys"]?["hints"] as JsonObject) : null);
            body.AddComponentParameter(2, nameof(CascadingValue<>.IsFixed), true);
            body.AddComponentParameter(3, nameof(CascadingValue<>.ChildContent), (RenderFragment)(content =>
            {
                content.OpenComponent(0, component);
                foreach (var (name, value) in parameters)
                {
                    content.AddComponentParameter(1, name, value);
                }
                content.CloseComponent();
            }));
            body.CloseComponent();
        }));
        builder.CloseComponent();
        if (Request.Preview is { } preview)
        {
            builder.OpenElement(5, "aronia-preview");
            builder.AddAttribute(6, "data-session", preview.Json.ToJsonString());
            builder.CloseElement();
            builder.OpenElement(7, "script");
            builder.AddAttribute(8, "type", "module");
            builder.AddAttribute(9, "src", EmbeddedScript.Overlay.Url);
            builder.CloseElement();
        }
    }
}
