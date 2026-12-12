using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Sections;
using Microsoft.AspNetCore.Components.Web;

namespace Aronia.Razor;

/// <summary>
/// Where the page's head goes: <c>&lt;SiteHead /&gt;</c> inside <c>&lt;head&gt;</c> in the site's <c>App.razor</c>. It shows what
/// <see cref="PageHead"/> says and what Blazor's own <c>PageTitle</c> and <c>HeadContent</c> do, so it takes the place of
/// <c>HeadOutlet</c>.
/// </summary>
public sealed class SiteHead : ComponentBase
{
    internal static readonly object Section = new();

    /// <inheritdoc/>
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.OpenComponent<HeadOutlet>(0);
        builder.CloseComponent();
        builder.OpenComponent<SectionOutlet>(1);
        builder.AddComponentParameter(2, nameof(SectionOutlet.SectionId), Section);
        builder.CloseComponent();
    }
}
